using System.Globalization;
using System.Security.Cryptography;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using AiAssistant.Storage;
using AiAssistant.Storage.KeyStores;
using AiAssistant.Storage.Media;
using AiAssistant.Storage.Sqlite;
using AiAssistant.Storage.Vectors;
using AiAssistant.Testing.Common;
using Microsoft.Data.Sqlite;

namespace AiAssistant.Storage.Tests;

[Trait("Category", "Unit")]
public sealed class N3SearchIndexTests : IDisposable
{
    private readonly string _tempRoot;

    public N3SearchIndexTests()
    {
        _tempRoot = TempArtifactDirectory.CreatePath("n3-search");
        Directory.CreateDirectory(_tempRoot);
    }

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
            // Ignore transient OS cleanup locks in temp dir.
        }
    }

    [Fact]
    public async Task Fts5_FindsThreeCharacterChineseSubstring_AndFallsBackForTwoCharacterQuery()
    {
        var fixture = await CreateFixtureAsync("fts");
        await fixture.Repository.AppendBatchAsync(
        [
            Event("evt_fts_long", "2026-12-07", "Rider", "项目管理 数据库 索引", "项目管理系统设计"),
            Event("evt_fts_short", "2026-12-07", "Chrome", "项目 周会", null)
        ], CancellationToken.None);

        var longResults = await QueryAsync(fixture.Repository, "项目管理");
        Assert.Contains(longResults, item => item.Id == "evt_fts_long");
        Assert.DoesNotContain(longResults, item => item.Id == "evt_fts_short");

        await using (var connection = await fixture.Factory.OpenConnectionAsync(CancellationToken.None))
        await using (var ftsCommand = connection.CreateCommand())
        {
            ftsCommand.CommandText = "SELECT count(*) FROM event_fts WHERE event_fts MATCH '\"项目管理\"';";
            var ftsHits = Convert.ToInt64(
                await ftsCommand.ExecuteScalarAsync(CancellationToken.None),
                CultureInfo.InvariantCulture);
            Assert.True(ftsHits > 0, "FTS5 trigram index should contain the Chinese phrase.");
        }

        var shortResults = await QueryAsync(fixture.Repository, "项目");
        Assert.Contains(shortResults, item => item.Id == "evt_fts_long");
        Assert.Contains(shortResults, item => item.Id == "evt_fts_short");
    }

    [Fact]
    public async Task VectorSearch_FiltersByLocalDateAndAppInsideIndex()
    {
        var fixture = await CreateFixtureAsync("vector-filter");
        await fixture.Repository.AppendBatchAsync(
        [
            Event("evt_old", "2026-12-01", "Rider", "old", null),
            Event("evt_new", "2026-12-07", "Chrome", "new", null)
        ], CancellationToken.None);

        if (!fixture.Factory.IsNativeSqliteVecLoaded)
        {
            Assert.Skip("sqlite-vec native binary is not available on this platform.");
        }

        using var vectors = new HybridSqliteVectorIndex(fixture.Factory);
        var model = new VectorModelDescriptor("n3-test", "1.0", 4);
        await vectors.UpsertAsync("evt_old", new float[] { 1.0f, 0.0f, 0.0f, 0.0f }, model, CancellationToken.None);
        await vectors.UpsertAsync("evt_new", new float[] { 0.9f, 0.1f, 0.0f, 0.0f }, model, CancellationToken.None);
        Assert.Equal(2, await CountAsync(fixture.Factory, "vec_events"));

        var all = await vectors.SearchAsync(
            new float[] { 1.0f, 0.0f, 0.0f, 0.0f },
            topK: 2,
            CancellationToken.None);
        Assert.Equal(["evt_old", "evt_new"], all.Select(hit => hit.EventId));

        var onlyNew = await vectors.SearchAsync(
            new float[] { 1.0f, 0.0f, 0.0f, 0.0f },
            topK: 2,
            new VectorSearchFilter(new DateOnly(2026, 12, 7), new DateOnly(2026, 12, 7)),
            CancellationToken.None);
        Assert.Single(onlyNew);
        Assert.Equal("evt_new", onlyNew[0].EventId);

        var onlyRider = await vectors.SearchAsync(
            new float[] { 1.0f, 0.0f, 0.0f, 0.0f },
            topK: 2,
            new VectorSearchFilter(AppNames: new HashSet<string>(StringComparer.Ordinal) { "Rider" }),
            CancellationToken.None);
        Assert.Single(onlyRider);
        Assert.Equal("evt_old", onlyRider[0].EventId);
    }

    [Fact]
    public async Task DataDeletion_RemovesDerivedVecRows_ForDateAndAll()
    {
        var fixture = await CreateFixtureAsync("delete");
        await fixture.Repository.AppendBatchAsync(
        [
            Event("evt_old", "2026-12-01", "Rider", "old", null),
            Event("evt_new", "2026-12-07", "Chrome", "new", null)
        ], CancellationToken.None);

        using (var vectors = new HybridSqliteVectorIndex(fixture.Factory))
        {
            var model = new VectorModelDescriptor("n3-test", "1.0", 4);
            await vectors.UpsertAsync("evt_old", new float[] { 1.0f, 0.0f, 0.0f, 0.0f }, model, CancellationToken.None);
            await vectors.UpsertAsync("evt_new", new float[] { 0.9f, 0.1f, 0.0f, 0.0f }, model, CancellationToken.None);
        }

        if (!fixture.Factory.IsNativeSqliteVecLoaded)
        {
            Assert.Skip("sqlite-vec native binary is not available on this platform.");
        }

        var deletion = new DataDeletionService(fixture.Factory, fixture.Repository);
        await deletion.PurgeDateAsync(new DateOnly(2026, 12, 1), CancellationToken.None);
        Assert.Equal(1, await CountAsync(fixture.Factory, "vec_events"));
        Assert.Equal(1, await CountAsync(fixture.Factory, "event_embeddings"));

        await deletion.PurgeAllAsync(CancellationToken.None);
        Assert.Equal(0, await CountAsync(fixture.Factory, "vec_events"));
        Assert.Equal(0, await CountAsync(fixture.Factory, "event_embeddings"));
    }

    [Fact]
    public async Task UnindexedBacklog_ReturnsNewestFirst_AndSkipsIndexedEvents()
    {
        var fixture = await CreateFixtureAsync("backlog");
        await fixture.Repository.AppendBatchAsync(
        [
            Event("evt_old", "2026-12-01", "Rider", "old", null),
            Event("evt_mid", "2026-12-05", "Rider", "mid", null),
            Event("evt_new", "2026-12-07", "Chrome", "new", null)
        ], CancellationToken.None);

        using var vectors = new HybridSqliteVectorIndex(fixture.Factory);
        var backlog = (IEmbeddingBacklog)fixture.Repository;
        var ids = await ReadBacklogIdsAsync(backlog, 10);
        Assert.Equal(["evt_new", "evt_mid", "evt_old"], ids);

        await vectors.UpsertAsync(
            "evt_new",
            new float[] { 1.0f, 0.0f, 0.0f, 0.0f },
            new VectorModelDescriptor("n3-test", "1.0", 4),
            CancellationToken.None);

        ids = await ReadBacklogIdsAsync(backlog, 10);
        Assert.Equal(["evt_mid", "evt_old"], ids);
    }

    [Fact]
    public async Task SoftDelete_HidesFromQueriesAndFilters_AndUndoRestores()
    {
        var fixture = await CreateFixtureAsync("soft-delete");
        var date = new DateOnly(2026, 12, 7);
        await fixture.Repository.AppendBatchAsync(
        [
            Event("evt_rider", "2026-12-07", "Rider", "迁移方案", "迁移方案"),
            Event("evt_chrome", "2026-12-07", "Chrome", "周会记录", "周会记录")
        ], CancellationToken.None);

        Assert.Equal(["Chrome", "Rider"], await fixture.Repository.ListAppNamesAsync(date, CancellationToken.None));
        Assert.True(await fixture.Repository.DeleteEventAsync("evt_rider", CancellationToken.None));

        Assert.Null(await fixture.Repository.GetByIdAsync("evt_rider", CancellationToken.None));
        Assert.Equal(["Chrome"], await fixture.Repository.ListAppNamesAsync(date, CancellationToken.None));
        var visible = new List<ActivityEvent>();
        await foreach (var item in fixture.Repository.QueryAsync(
                           new EventQuery(LocalDate: date, AppName: "Rider", Limit: 10),
                           CancellationToken.None))
        {
            visible.Add(item);
        }

        Assert.Empty(visible);
        Assert.Equal(2L, await CountAsync(fixture.Factory, "events")); // soft-deleted row is retained

        Assert.True(await fixture.Repository.UndoDeleteEventAsync("evt_rider", CancellationToken.None));
        Assert.NotNull(await fixture.Repository.GetByIdAsync("evt_rider", CancellationToken.None));
        Assert.Contains("Rider", await fixture.Repository.ListAppNamesAsync(date, CancellationToken.None));
    }

    [Fact]
    public async Task MeetingSchema_AddsNoSpeakerColumnsOrMeetingTable()
    {
        var fixture = await CreateFixtureAsync("meeting-schema");
        await using var connection = await fixture.Factory.OpenConnectionAsync(CancellationToken.None);

        var columns = new List<string>();
        await using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info(events);";
            await using var reader = await pragma.ExecuteReaderAsync(CancellationToken.None);
            while (await reader.ReadAsync(CancellationToken.None))
            {
                columns.Add(reader.GetString(1));
            }
        }

        Assert.DoesNotContain(columns, name =>
            name.Contains("speaker", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("voiceprint", StringComparison.OrdinalIgnoreCase));

        await using var tables = connection.CreateCommand();
        tables.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name LIKE 'meeting%';";
        var meetingTables = Convert.ToInt64(
            await tables.ExecuteScalarAsync(CancellationToken.None),
            CultureInfo.InvariantCulture);
        Assert.Equal(0, meetingTables);
    }

    [Fact]
    public async Task MeetingMarker_PersistsAndClearsWithoutTouchingContent()
    {
        var fixture = await CreateFixtureAsync("meeting-marker");
        await fixture.Repository.AppendBatchAsync(
        [
            Event("evt_meeting", "2026-12-09", "Zoom", "确认迁移范围", "Zoom Meeting")
        ], CancellationToken.None);

        Assert.True(await fixture.Repository.SetMeetingMarkerAsync(
            "evt_meeting",
            marked: true,
            CancellationToken.None));

        var marked = await fixture.Repository.GetByIdAsync("evt_meeting", CancellationToken.None);
        Assert.NotNull(marked);
        Assert.True(MeetingMetadata.IsManual(marked.Metadata));
        Assert.Equal("确认迁移范围", marked.ExtractedText);
        Assert.Equal("Zoom Meeting", marked.WindowTitle);

        Assert.True(await fixture.Repository.SetMeetingMarkerAsync(
            "evt_meeting",
            marked: false,
            CancellationToken.None));
        var cleared = await fixture.Repository.GetByIdAsync("evt_meeting", CancellationToken.None);
        Assert.NotNull(cleared);
        Assert.False(MeetingMetadata.IsManual(cleared.Metadata));
        Assert.Equal("确认迁移范围", cleared.ExtractedText);

        Assert.False(await fixture.Repository.SetMeetingMarkerAsync(
            "evt_missing",
            marked: true,
            CancellationToken.None));
    }

    [Fact]
    public async Task Merge_HidesSourcesAndDropsTheirVectors_AndUndoRestoresEverything()
    {
        var fixture = await CreateFixtureAsync("merge");
        var date = new DateOnly(2026, 12, 9);
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var riderOld = Event("evt_rider_old", "2026-12-09", "Rider", "迁移方案 v1", "迁移方案 v1") with
        {
            EndedAtUtc = start.AddMinutes(5)
        };
        var riderNew = Event("evt_rider_new", "2026-12-09", "Rider", "迁移方案 v2", "迁移方案 v2") with
        {
            EndedAtUtc = start.AddMinutes(8)
        };
        await fixture.Repository.AppendBatchAsync(
        [
            riderOld,
            riderNew,
            Event("evt_chrome", "2026-12-09", "Chrome", "周会", "周会")
        ], CancellationToken.None);

        using (var vectors = new HybridSqliteVectorIndex(fixture.Factory))
        {
            var model = new VectorModelDescriptor("merge-test", "1.0", 4);
            await vectors.UpsertAsync("evt_rider_old", new float[] { 1.0f, 0.0f, 0.0f, 0.0f }, model, CancellationToken.None);
            await vectors.UpsertAsync("evt_rider_new", new float[] { 0.9f, 0.1f, 0.0f, 0.0f }, model, CancellationToken.None);
        }

        var merged = new ActivityEvent(
            "evt_merged",
            riderOld.Timestamp,
            SourceKind.WindowActivity,
            "Rider",
            "迁移方案 v2",
            extractedText: "迁移方案 v1\n迁移方案 v2",
            endedAtUtc: riderNew.EndedAtUtc,
            metadata: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [EventMergeMetadata.VersionKey] = EventMergeMetadata.CurrentVersion,
                [EventMergeMetadata.SourceIdsKey] = "evt_rider_new,evt_rider_old",
                [EventMergeMetadata.SourceCountKey] = "2"
            });

        Assert.True(await fixture.Repository.MergeEventsAsync(
            merged,
            ["evt_rider_new", "evt_rider_old"],
            CancellationToken.None));

        Assert.Null(await fixture.Repository.GetByIdAsync("evt_rider_old", CancellationToken.None));
        Assert.Null(await fixture.Repository.GetByIdAsync("evt_rider_new", CancellationToken.None));
        Assert.NotNull(await fixture.Repository.GetByIdAsync("evt_merged", CancellationToken.None));
        Assert.Equal(["Chrome", "Rider"], await fixture.Repository.ListAppNamesAsync(date, CancellationToken.None));

        var riderEvents = new List<ActivityEvent>();
        await foreach (var item in fixture.Repository.QueryAsync(
                           new EventQuery(LocalDate: date, AppName: "Rider", Limit: 10),
                           CancellationToken.None))
        {
            riderEvents.Add(item);
        }

        Assert.Single(riderEvents);
        Assert.Equal("evt_merged", riderEvents[0].Id);
        Assert.Equal(0, await CountAsync(fixture.Factory, "event_embeddings"));

        Assert.True(await fixture.Repository.UndoMergeAsync("evt_merged", CancellationToken.None));
        Assert.Null(await fixture.Repository.GetByIdAsync("evt_merged", CancellationToken.None));
        Assert.NotNull(await fixture.Repository.GetByIdAsync("evt_rider_old", CancellationToken.None));
        Assert.NotNull(await fixture.Repository.GetByIdAsync("evt_rider_new", CancellationToken.None));
        Assert.Equal(3L, await CountAsync(fixture.Factory, "events"));
    }

    [Fact]
    public async Task Merge_RefusesAStalePageWithoutWritingTheMergedRow()
    {
        var fixture = await CreateFixtureAsync("merge-stale");
        var timestamp = OccurredTimestamp.FromInstant(
            new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero),
            TimeZoneInfo.Utc);
        await fixture.Repository.AppendBatchAsync(
        [
            new ActivityEvent("evt_only", timestamp, SourceKind.WindowActivity, "Rider", "迁移方案")
        ], CancellationToken.None);
        var merged = new ActivityEvent(
            "evt_merged_stale",
            timestamp,
            SourceKind.WindowActivity,
            "Rider",
            "迁移方案",
            metadata: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [EventMergeMetadata.VersionKey] = EventMergeMetadata.CurrentVersion
            });

        var mergedOk = await fixture.Repository.MergeEventsAsync(
            merged,
            ["evt_only", "evt_missing"],
            CancellationToken.None);

        Assert.False(mergedOk);
        Assert.Null(await fixture.Repository.GetByIdAsync("evt_merged_stale", CancellationToken.None));
        Assert.NotNull(await fixture.Repository.GetByIdAsync("evt_only", CancellationToken.None));
    }

    [Fact]
    public async Task StagedRebuild_KeepsLiveVectorsUntilSwap_ThenServesTheNewModel()
    {
        var fixture = await CreateFixtureAsync("staged-rebuild");
        var date = new DateOnly(2026, 12, 9);
        await fixture.Repository.AppendBatchAsync(
        [
            Event("evt_old", "2026-12-09", "Rider", "迁移方案", "迁移方案"),
            Event("evt_new", "2026-12-09", "Chrome", "周会", "周会")
        ], CancellationToken.None);

        using var vectors = new HybridSqliteVectorIndex(fixture.Factory);
        var previous = new VectorModelDescriptor("previous-model", "1.0", 4);
        await vectors.UpsertAsync("evt_old", new float[] { 1.0f, 0.0f, 0.0f, 0.0f }, previous, CancellationToken.None);
        await vectors.UpsertAsync("evt_new", new float[] { 0.9f, 0.1f, 0.0f, 0.0f }, previous, CancellationToken.None);

        var target = new VectorModelDescriptor("target-model", "1.0", 3);
        await vectors.BeginStagedRebuildAsync(target, CancellationToken.None);
        await vectors.UpsertStagedAsync("evt_old", new float[] { 1.0f, 0.0f, 0.0f }, target, CancellationToken.None);
        await vectors.UpsertStagedAsync("evt_new", new float[] { 0.0f, 1.0f, 0.0f }, target, CancellationToken.None);

        // The target model differs from the live one; mixing spaces would produce wrong
        // neighbors, so vector recall stays off until the atomic swap.
        Assert.Empty(await vectors.SearchAsync(
            new float[] { 1.0f, 0.0f, 0.0f, 0.0f },
            topK: 2,
            CancellationToken.None));
        Assert.Equal(2, await CountAsync(fixture.Factory, "event_embeddings"));
        Assert.Equal(2, await CountAsync(fixture.Factory, "event_embeddings_staging"));

        await vectors.CommitStagedRebuildAsync(CancellationToken.None);

        Assert.Equal(2, await CountAsync(fixture.Factory, "event_embeddings"));
        Assert.Equal(0, await CountAsync(fixture.Factory, "event_embeddings_staging"));
        var metadata = await vectors.GetMetadataAsync(CancellationToken.None);
        Assert.Equal("target-model", metadata.ActiveModel?.ModelId);
        Assert.Equal(3, metadata.ActiveModel?.Dimensions);

        var hits = await vectors.SearchAsync(
            new float[] { 1.0f, 0.0f, 0.0f },
            topK: 2,
            new VectorSearchFilter(date, date),
            CancellationToken.None);
        Assert.Equal(2, hits.Count);
        Assert.Equal("evt_old", hits[0].EventId);
    }

    [Fact]
    public async Task Migration_AdvancesSchemaToFullTextAndVectorMetadataVersion()
    {
        var fixture = await CreateFixtureAsync("schema");
        var health = await fixture.Maintenance.CheckHealthAsync(CancellationToken.None);
        Assert.Equal(SchemaVersion.Current.Number, health.SchemaVersion.Number);

        await using var connection = await fixture.Factory.OpenConnectionAsync(CancellationToken.None);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT count(*) FROM sqlite_schema
            WHERE type = 'table' AND name IN ('event_fts', 'embedding_rebuild_state');
            """;
        Assert.Equal(2L, Convert.ToInt64(await command.ExecuteScalarAsync(CancellationToken.None), CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task RebuildCheckpoint_RoundTripsAndClears()
    {
        var fixture = await CreateFixtureAsync("checkpoint");
        var store = new SqliteRebuildCheckpointStore(fixture.Factory);
        var checkpoint = new RebuildCheckpoint(
            "n3-test",
            "1.0",
            4,
            new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero),
            "evt_mid");

        await store.SaveAsync(VectorIndexNames.Primary, checkpoint, CancellationToken.None);
        var loaded = await store.GetAsync(VectorIndexNames.Primary, CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.Equal(checkpoint.ModelId, loaded!.ModelId);
        Assert.Equal(checkpoint.Dimensions, loaded.Dimensions);
        Assert.Equal(checkpoint.LastEventId, loaded.LastEventId);
        Assert.Equal(checkpoint.LastOccurredAtUtc, loaded.LastOccurredAtUtc);

        await store.ClearAsync(VectorIndexNames.Primary, CancellationToken.None);
        Assert.Null(await store.GetAsync(VectorIndexNames.Primary, CancellationToken.None));
    }

    private async Task<Fixture> CreateFixtureAsync(string folder)
    {
        var options = new StorageOptions { DataDirectory = Path.Combine(_tempRoot, folder) };
        var keyStore = new StaticKeyStore(RandomNumberGenerator.GetBytes(32));
        var factory = new EncryptedSqliteConnectionFactory(options, keyStore);
        var maintenance = new SqliteDatabaseMaintenanceService(factory);
        await maintenance.InitializeAsync(CancellationToken.None);
        var media = new AesGcmMediaStore(factory, keyStore);
        var repository = new SqliteEventRepository(factory, media);
        return new Fixture(factory, maintenance, repository);
    }

    private static ActivityEvent Event(
        string id,
        string localDate,
        string app,
        string text,
        string? title)
    {
        var date = DateOnly.ParseExact(localDate, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var timestamp = OccurredTimestamp.FromInstant(
            new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero),
            TimeZoneInfo.Utc);
        return new ActivityEvent(
            id,
            timestamp,
            SourceKind.WindowActivity,
            app,
            title ?? text,
            extractedText: text);
    }

    private static async Task<List<string>> ReadBacklogIdsAsync(IEmbeddingBacklog backlog, int limit)
    {
        var ids = new List<string>();
        await foreach (var item in backlog.QueryUnindexedAsync(limit, CancellationToken.None))
        {
            ids.Add(item.Id);
        }

        return ids;
    }

    private static async Task<List<ActivityEvent>> QueryAsync(IEventRepository repository, string keyword)
    {
        var results = new List<ActivityEvent>();
        await foreach (var item in repository.QueryAsync(
                           new EventQuery(SearchKeyword: keyword, Limit: 10),
                           CancellationToken.None))
        {
            results.Add(item);
        }

        return results;
    }

    private static async Task<long> CountAsync(EncryptedSqliteConnectionFactory factory, string table)
    {
        await using var connection = await factory.OpenConnectionAsync(CancellationToken.None);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM {table};";
        return Convert.ToInt64(await command.ExecuteScalarAsync(CancellationToken.None), CultureInfo.InvariantCulture);
    }

    private sealed record Fixture(
        EncryptedSqliteConnectionFactory Factory,
        SqliteDatabaseMaintenanceService Maintenance,
        SqliteEventRepository Repository);
}
