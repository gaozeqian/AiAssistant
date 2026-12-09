using System.Net;
using System.Text;
using System.Text.Json;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using AiAssistant.Models;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiAssistant.Models.Tests;

[Trait("Category", "Unit")]
public sealed class EmbeddingAndBenchmarkTests
{
    [Fact]
    public async Task EmbeddingIndexer_WritesVersionedVectors_AndRebuildUsesGenerator()
    {
        var events = new FakeEventRepository(
        [
            Event("e1", "Rider", "Main.cs"),
            Event("e2", "Chrome", "Docs")
        ]);
        var model = new FakeEmbeddingModel();
        var vectors = new FakeVectorIndex();
        var indexer = new EventEmbeddingIndexer(events, vectors, model);

        var indexed = await indexer.IndexDateAsync(new DateOnly(2026, 11, 20), CancellationToken.None);
        Assert.Equal(2, indexed);
        Assert.Equal(2, vectors.Upserts.Count);
        Assert.Equal("embeddinggemma-2:740m", vectors.Upserts[0].Model.ModelId);
        Assert.Equal(3, vectors.Upserts[0].Model.Dimensions);

        var rebuilt = await indexer.RebuildAllAsync(CancellationToken.None);
        Assert.Equal(2, rebuilt);
        Assert.NotNull(vectors.RebuiltModel);
        Assert.Equal(2, vectors.RebuiltCount);
    }

    [Fact]
    public async Task EmbeddingIndexer_TitleTextStyle_UsesStructuredDocumentTextAndVersion()
    {
        var events = new FakeEventRepository([Event("e1", "Rider", "Main.cs")]);
        var model = new FakeEmbeddingModel();
        var vectors = new FakeVectorIndex();
        var indexer = new EventEmbeddingIndexer(
            events,
            vectors,
            model,
            ModelEndpointTier.LocalOffline,
            documentStyle: "title-text");

        var indexed = await indexer.IndexDateAsync(new DateOnly(2026, 11, 20), CancellationToken.None);

        Assert.Equal(1, indexed);
        Assert.Contains(model.Inputs, input => input.StartsWith("title: Main.cs | text:", StringComparison.Ordinal));
        Assert.Equal("1.1-title-text", vectors.Upserts[0].Model.ModelVersion);
    }

    [Fact]
    public async Task BenchmarkRunner_UsesConfiguredTier()
    {
        var model = new BenchmarkModel();
        var runner = new ModelBenchmarkRunner(model, ModelEndpointTier.CorporateIntranet);

        var report = await runner.RunAsync(CancellationToken.None);

        Assert.Equal(ModelEndpointTier.CorporateIntranet, model.LastTier);
        Assert.Equal(model.ChatModelId, report.ChatModel);
    }

    [Fact]
    public async Task BenchmarkRunner_ScoresJsonComplianceAndExportsMarkdown()
    {
        var report = await new ModelBenchmarkRunner(new BenchmarkModel()).RunAsync(CancellationToken.None);

        Assert.Equal(3, report.Cases.Count);
        Assert.Equal(1.0, report.SuccessRate);
        Assert.Equal(1.0, report.JsonComplianceRate);
        Assert.Contains("本机模型基准报告", report.ToMarkdown(), StringComparison.Ordinal);
        Assert.Contains("结构化 JSON", report.ToMarkdown(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task EmbeddingIndexer_ResumesFromCheckpoint_WhenActiveModelMatches()
    {
        var events = new FakeEventRepository(
        [
            Event("e1", "Rider", "Oldest", minute: 0),
            Event("e2", "Rider", "Middle", minute: 10),
            Event("e3", "Rider", "Newest", minute: 20)
        ]);
        var model = new FakeEmbeddingModel();
        var vectors = new FakeVectorIndex();
        var checkpoints = new FakeCheckpointStore();
        await checkpoints.SaveAsync(
            VectorIndexNames.Primary,
            new RebuildCheckpoint(
                model.EmbeddingModelId,
                "1.0",
                3,
                new DateTimeOffset(2026, 11, 20, 1, 10, 0, TimeSpan.Zero),
                "e2"),
            CancellationToken.None);

        var indexer = new EventEmbeddingIndexer(
            events,
            vectors,
            model,
            checkpointStore: checkpoints);

        var indexed = await indexer.RebuildAllAsync(CancellationToken.None);

        Assert.Equal(1, indexed);
        Assert.Contains(vectors.Upserts, upsert => upsert.EventId == "e1");
        Assert.DoesNotContain(vectors.Upserts, upsert => upsert.EventId is "e2" or "e3");
        Assert.Null(await checkpoints.GetAsync(VectorIndexNames.Primary, CancellationToken.None));
    }

    [Fact]
    public async Task EmbeddingIndexer_ModelChange_BuildsInStagingThenSwaps()
    {
        var events = new FakeEventRepository(
        [
            Event("e1", "Rider", "Oldest", minute: 0),
            Event("e2", "Rider", "Newest", minute: 10)
        ]);
        var model = new FakeEmbeddingModel();
        var vectors = new FakeVectorIndex
        {
            ActiveModel = new VectorModelDescriptor("previous-model", "1.0", 3)
        };
        var checkpoints = new FakeCheckpointStore();
        var indexer = new EventEmbeddingIndexer(
            events,
            vectors,
            model,
            checkpointStore: checkpoints);

        var indexed = await indexer.RebuildAllAsync(CancellationToken.None);

        Assert.Equal(2, indexed);
        Assert.Equal(1, vectors.StagedBegins);
        Assert.Equal(1, vectors.StagedCommits);
        Assert.Equal(2, vectors.Upserts.Count); // only the atomic commit exposes new vectors
        Assert.All(vectors.Upserts, upsert => Assert.Equal(model.EmbeddingModelId, upsert.Model.ModelId));
        Assert.Null(await checkpoints.GetAsync(VectorIndexNames.Staging, CancellationToken.None));
        Assert.Null(await checkpoints.GetAsync(VectorIndexNames.Primary, CancellationToken.None));
    }

    [Fact]
    public async Task EmbeddingIndexer_ResumesStagedRebuild_WithoutClearingStagingAgain()
    {
        var events = new FakeEventRepository(
        [
            Event("e1", "Rider", "Oldest", minute: 0),
            Event("e2", "Rider", "Middle", minute: 10),
            Event("e3", "Rider", "Newest", minute: 20)
        ]);
        var model = new FakeEmbeddingModel();
        var vectors = new FakeVectorIndex
        {
            ActiveModel = new VectorModelDescriptor("previous-model", "1.0", 3)
        };
        var checkpoints = new FakeCheckpointStore();
        await checkpoints.SaveAsync(
            VectorIndexNames.Staging,
            new RebuildCheckpoint(
                model.EmbeddingModelId,
                "1.0",
                3,
                new DateTimeOffset(2026, 11, 20, 1, 10, 0, TimeSpan.Zero),
                "e2"),
            CancellationToken.None);
        var indexer = new EventEmbeddingIndexer(
            events,
            vectors,
            model,
            checkpointStore: checkpoints);

        var indexed = await indexer.RebuildAllAsync(CancellationToken.None);

        Assert.Equal(1, indexed);
        Assert.Equal(0, vectors.StagedBegins);
        // Commit moves the staged rows into the live collection in the fake, so assert there.
        Assert.Contains(vectors.Upserts, upsert => upsert.EventId == "e1");
        Assert.DoesNotContain(vectors.Upserts, upsert => upsert.EventId is "e2" or "e3");
        Assert.Empty(vectors.StagedUpserts);
        Assert.Equal(1, vectors.StagedCommits);
    }

    [Fact]
    public async Task EventIndexWorker_ResumesPendingRebuildBeforeBacklog()
    {
        var item = Event("e1", "Rider", "Oldest");
        var model = new FakeEmbeddingModel();
        var vectors = new FakeVectorIndex();
        var checkpoints = new FakeCheckpointStore();
        await checkpoints.SaveAsync(
            VectorIndexNames.Primary,
            new RebuildCheckpoint(
                model.EmbeddingModelId,
                "1.0",
                3,
                LastOccurredAtUtc: null,
                LastEventId: null),
            CancellationToken.None);
        var indexer = new EventEmbeddingIndexer(
            new FakeEventRepository([item]),
            vectors,
            model,
            checkpointStore: checkpoints);
        var options = new EventIndexOptions
        {
            BatchSize = 10,
            IdleDelay = TimeSpan.FromMilliseconds(10),
            BusyDelay = TimeSpan.FromMilliseconds(10),
            ErrorDelay = TimeSpan.FromMilliseconds(10)
        };

        await using var worker = new EventIndexWorker(
            new FakeBacklog([]),
            indexer,
            model,
            options,
            NullLogger<EventIndexWorker>.Instance,
            checkpointStore: checkpoints);

        await worker.StartAsync(CancellationToken.None);
        await vectors.Upserted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Upserted fires inside the batch; the checkpoint is cleared only after the loop ends.
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (await checkpoints.GetAsync(VectorIndexNames.Primary, CancellationToken.None) is not null &&
               DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(10, CancellationToken.None);
        }

        Assert.Contains(vectors.Upserts, upsert => upsert.EventId == "e1");
        Assert.Null(await checkpoints.GetAsync(VectorIndexNames.Primary, CancellationToken.None));
    }

    [Fact]
    public async Task EventIndexWorker_RebuildsWhenTheActiveModelChanged()
    {
        var item = Event("e1", "Rider", "Oldest");
        var model = new FakeEmbeddingModel();
        var vectors = new FakeVectorIndex
        {
            ActiveModel = new VectorModelDescriptor("previous-model", "1.0", 3),
            IndexedCount = 1
        };
        var checkpoints = new FakeCheckpointStore();
        var indexer = new EventEmbeddingIndexer(
            new FakeEventRepository([item]),
            vectors,
            model,
            checkpointStore: checkpoints);
        var options = new EventIndexOptions
        {
            BatchSize = 10,
            IdleDelay = TimeSpan.FromMilliseconds(10),
            BusyDelay = TimeSpan.FromMilliseconds(10),
            ErrorDelay = TimeSpan.FromMilliseconds(10)
        };

        await using var worker = new EventIndexWorker(
            new FakeBacklog([]),
            indexer,
            model,
            options,
            NullLogger<EventIndexWorker>.Instance,
            checkpointStore: checkpoints);

        await worker.StartAsync(CancellationToken.None);
        await vectors.StagedCommitted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, vectors.StagedBegins);
        Assert.Contains(vectors.Upserts, upsert => upsert.EventId == "e1");
    }

    [Fact]
    public async Task EmbeddingIndexer_LoadsAllPagesBeyondSinglePageLimit()
    {
        var events = Enumerable.Range(0, 1001)
            .Select(index => Event($"e{index:D4}", "Rider", $"Title {index}"))
            .ToArray();
        var model = new FakeEmbeddingModel();
        var vectors = new FakeVectorIndex();
        var indexer = new EventEmbeddingIndexer(new FakeEventRepository(events), vectors, model);

        var indexed = await indexer.IndexDateAsync(new DateOnly(2026, 11, 20), CancellationToken.None);

        Assert.Equal(1001, indexed);
        Assert.Equal(1001, vectors.Upserts.Count);
    }

    [Fact]
    public async Task EventIndexWorker_IndexesBacklog_WhenModelOperational()
    {
        var item = Event("e1", "Rider", "Main.cs");
        var events = new FakeEventRepository([item]);
        var model = new FakeEmbeddingModel();
        var vectors = new FakeVectorIndex();
        var indexer = new EventEmbeddingIndexer(events, vectors, model);
        var options = new EventIndexOptions
        {
            BatchSize = 10,
            IdleDelay = TimeSpan.FromMilliseconds(10),
            BusyDelay = TimeSpan.FromMilliseconds(10),
            ErrorDelay = TimeSpan.FromMilliseconds(10)
        };

        await using var worker = new EventIndexWorker(
            new FakeBacklog([item]),
            indexer,
            model,
            options,
            NullLogger<EventIndexWorker>.Instance);

        await worker.StartAsync(CancellationToken.None);
        await vectors.Upserted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains(vectors.Upserts, upsert => upsert.EventId == "e1");
    }

    [Fact]
    public async Task EventIndexWorker_PublicCloudTier_WaitsForRuntimeConsent()
    {
        var item = Event("e1", "Rider", "Main.cs");
        var events = new FakeEventRepository([item]);
        var model = new FakeEmbeddingModel();
        var vectors = new FakeVectorIndex();
        var indexer = new EventEmbeddingIndexer(events, vectors, model);
        var consent = new PublicCloudConsentGate();
        var options = new EventIndexOptions
        {
            BatchSize = 10,
            EmbeddingTier = ModelEndpointTier.PublicCloud,
            IdleDelay = TimeSpan.FromMilliseconds(10),
            BusyDelay = TimeSpan.FromMilliseconds(10),
            ErrorDelay = TimeSpan.FromMilliseconds(10)
        };

        await using var worker = new EventIndexWorker(
            new FakeBacklog([item]),
            indexer,
            model,
            options,
            NullLogger<EventIndexWorker>.Instance,
            consent);

        await worker.StartAsync(CancellationToken.None);
        await Task.Delay(TimeSpan.FromMilliseconds(200), CancellationToken.None);

        // Without this session's consent, no event text may leave for the public endpoint.
        Assert.Empty(model.Inputs);
        Assert.Empty(vectors.Upserts);

        consent.Grant("test consent");
        await vectors.Upserted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(vectors.Upserts, upsert => upsert.EventId == "e1");
    }

    private static ActivityEvent Event(string id, string app, string title, int minute = 0) =>
        new(
            id,
            OccurredTimestamp.FromInstant(
                new DateTimeOffset(2026, 11, 20, 1, minute, 0, TimeSpan.Zero),
                TimeZoneInfo.Utc),
            SourceKind.WindowActivity,
            app,
            title);

    private sealed class FakeEventRepository(IReadOnlyList<ActivityEvent> events) : IEventRepository
    {
        public Task AppendBatchAsync(IReadOnlyList<ActivityEvent> items, CancellationToken ct) => Task.CompletedTask;
        public Task AppendWithMediaBatchAsync(IReadOnlyList<EventWithMediaWrite> items, CancellationToken ct) => Task.CompletedTask;

        public async IAsyncEnumerable<ActivityEvent> QueryAsync(
            EventQuery query,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            var filtered = events.AsEnumerable();
            if (query.LocalDate.HasValue)
            {
                filtered = filtered.Where(item => item.Timestamp.LocalDate == query.LocalDate.Value);
            }

            if (query.Before is { } cursor)
            {
                filtered = filtered.Where(item =>
                    item.Timestamp.OccurredAtUtc < cursor.OccurredAtUtc ||
                    (item.Timestamp.OccurredAtUtc == cursor.OccurredAtUtc &&
                     string.CompareOrdinal(item.Id, cursor.EventId) < 0));
            }

            filtered = query.Descending
                ? filtered.OrderByDescending(item => item.Timestamp.OccurredAtUtc)
                    .ThenByDescending(item => item.Id, StringComparer.Ordinal)
                : filtered.OrderBy(item => item.Timestamp.OccurredAtUtc)
                    .ThenBy(item => item.Id, StringComparer.Ordinal);

            foreach (var item in filtered.Take(Math.Clamp(query.Limit, 1, 10_000)))
            {
                yield return item;
            }
        }

        public Task<ActivityEvent?> GetByIdAsync(string eventId, CancellationToken ct) =>
            Task.FromResult(events.FirstOrDefault(item => item.Id == eventId));
        public Task<IReadOnlyList<DateOnly>> ListActiveDatesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DateOnly>>(events.Select(item => item.Timestamp.LocalDate).Distinct().ToArray());
        public Task<bool> DeleteEventAsync(string eventId, CancellationToken ct) => Task.FromResult(false);
        public Task<int> PurgeDateAsync(DateOnly localDate, CancellationToken ct) => Task.FromResult(0);
    }

    private sealed class FakeCheckpointStore : IRebuildCheckpointStore
    {
        private readonly Dictionary<string, RebuildCheckpoint> _checkpoints = new(StringComparer.Ordinal);

        public Task<RebuildCheckpoint?> GetAsync(string indexName, CancellationToken ct) =>
            Task.FromResult(_checkpoints.TryGetValue(indexName, out var checkpoint) ? checkpoint : null);

        public Task SaveAsync(string indexName, RebuildCheckpoint checkpoint, CancellationToken ct)
        {
            _checkpoints[indexName] = checkpoint;
            return Task.CompletedTask;
        }

        public Task ClearAsync(string indexName, CancellationToken ct)
        {
            _checkpoints.Remove(indexName);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeBacklog(IReadOnlyList<ActivityEvent> events) : IEmbeddingBacklog
    {
        public async IAsyncEnumerable<ActivityEvent> QueryUnindexedAsync(
            int limit,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            foreach (var item in events.Take(limit))
            {
                yield return item;
            }
        }
    }

    private sealed class FakeEmbeddingModel : IModelGateway
    {
        public List<string> Inputs { get; } = [];

        public CapabilityState Capability => CapabilityState.Supported(CapabilityKind.ModelGateway, "fake");
        public string ChatModelId => "fake-chat";
        public string EmbeddingModelId => "embeddinggemma-2:740m";

        public Task<ModelCompletionResult> CompleteAsync(ModelCompletionRequest request, CancellationToken ct) =>
            Task.FromResult(new ModelCompletionResult("{}", ChatModelId, ModelEndpointTier.LocalOffline, false, TimeSpan.Zero));

        public Task<ModelEmbeddingResult> EmbedAsync(ModelEmbeddingRequest request, CancellationToken ct)
        {
            Inputs.AddRange(request.Inputs);
            return Task.FromResult(new ModelEmbeddingResult(
                request.Inputs.Select((_, index) => new ReadOnlyMemory<float>([0.1f + index, 0.2f, 0.3f])).ToArray(),
                EmbeddingModelId,
                3));
        }

        public Task<ModelCapabilitySnapshot> ProbeAsync(CancellationToken ct) =>
            Task.FromResult(new ModelCapabilitySnapshot(true, true, ChatModelId, EmbeddingModelId, ModelEndpointTier.LocalOffline, "ok"));
    }

    private sealed class FakeVectorIndex : IVectorIndex, IStagedVectorIndex
    {
        public List<(string EventId, VectorModelDescriptor Model)> Upserts { get; } = [];
        public List<(string EventId, VectorModelDescriptor Model)> StagedUpserts { get; } = [];
        public TaskCompletionSource<bool> Upserted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public VectorModelDescriptor? RebuiltModel { get; private set; }
        public int RebuiltCount { get; private set; }
        public VectorModelDescriptor? ActiveModel { get; set; }
        public long IndexedCount { get; set; }
        public int StagedBegins { get; private set; }
        public int StagedCommits { get; private set; }
        public TaskCompletionSource<bool> StagedCommitted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<VectorIndexMetadata> GetMetadataAsync(CancellationToken ct) =>
            Task.FromResult(new VectorIndexMetadata("fake", false, ActiveModel, IndexedCount));

        public Task UpsertAsync(string eventId, ReadOnlyMemory<float> embedding, VectorModelDescriptor model, CancellationToken ct)
        {
            Upserts.Add((eventId, model));
            Upserted.TrySetResult(true);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<VectorSearchHit>> SearchAsync(ReadOnlyMemory<float> queryEmbedding, int topK, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<VectorSearchHit>>([]);

        public async Task RebuildAsync(
            VectorModelDescriptor targetModel,
            Func<CancellationToken, IAsyncEnumerable<(string EventId, ReadOnlyMemory<float> Embedding)>> generator,
            CancellationToken ct)
        {
            RebuiltModel = targetModel;
            RebuiltCount = 0;
            await foreach (var _ in generator(ct))
            {
                RebuiltCount++;
            }
        }

        public Task BeginStagedRebuildAsync(VectorModelDescriptor targetModel, CancellationToken ct)
        {
            StagedBegins++;
            StagedUpserts.Clear();
            ActiveModel = targetModel;
            return Task.CompletedTask;
        }

        public Task UpsertStagedAsync(
            string eventId,
            ReadOnlyMemory<float> embedding,
            VectorModelDescriptor model,
            CancellationToken ct)
        {
            StagedUpserts.Add((eventId, model));
            Upserted.TrySetResult(true);
            return Task.CompletedTask;
        }

        public Task CommitStagedRebuildAsync(CancellationToken ct)
        {
            StagedCommits++;
            Upserts.AddRange(StagedUpserts);
            StagedUpserts.Clear();
            StagedCommitted.TrySetResult(true);
            return Task.CompletedTask;
        }
    }

    private sealed class BenchmarkModel : IModelGateway
    {
        public ModelEndpointTier? LastTier { get; private set; }

        public CapabilityState Capability => CapabilityState.Supported(CapabilityKind.ModelGateway, "fake");
        public string ChatModelId => "gemma4:12b";
        public string EmbeddingModelId => "embeddinggemma-2:740m";

        public Task<ModelCompletionResult> CompleteAsync(ModelCompletionRequest request, CancellationToken ct)
        {
            LastTier = request.Tier;
            var text = request.UserPrompt.Contains("只输出 JSON", StringComparison.Ordinal)
                ? """
                  ```json
                  {"overview":"总结","highlights":["成果"],"standup":{"today":"计划"}}
                  ```
                  """
                : "完成代码评审与数据库迁移。";
            return Task.FromResult(new ModelCompletionResult(text, ChatModelId, ModelEndpointTier.LocalOffline, false, TimeSpan.FromMilliseconds(5)));
        }

        public Task<ModelEmbeddingResult> EmbedAsync(ModelEmbeddingRequest request, CancellationToken ct) =>
            Task.FromResult(new ModelEmbeddingResult([], EmbeddingModelId, 0));

        public Task<ModelCapabilitySnapshot> ProbeAsync(CancellationToken ct) =>
            Task.FromResult(new ModelCapabilitySnapshot(true, true, ChatModelId, EmbeddingModelId, ModelEndpointTier.LocalOffline, "ok"));
    }
}

