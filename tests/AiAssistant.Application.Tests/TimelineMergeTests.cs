using System.Globalization;
using System.Runtime.CompilerServices;
using AiAssistant.Application.Ports;
using AiAssistant.Application.UseCases;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;

namespace AiAssistant.Application.Tests;

[Trait("Category", "Unit")]
public sealed class TimelineMergeTests
{
    [Fact]
    public void PlanAdjacentMerge_ExpandsAcrossContiguousSameAppEvents()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var events = new[]
        {
            Event("chrome", start.AddMinutes(10), "Chrome", "周会"),
            Event("rider-4", start.AddMinutes(8), "Rider", "迁移方案", ended: start.AddMinutes(8)),
            Event("rider-3", start.AddMinutes(6), "Rider", "迁移方案", text: "迁移方案 v3", ended: start.AddMinutes(7)),
            Event("rider-2", start, "Rider", "迁移方案", text: "迁移方案 v2", ended: start.AddMinutes(5)),
            Event("rider-1", start.AddMinutes(-10), "Rider", "迁移方案", text: "迁移方案 v1", ended: start.AddMinutes(-5))
        };

        var plan = CreateUseCase().PlanAdjacentMerge(events, "rider-4");

        Assert.NotNull(plan);
        Assert.Equal(4, plan!.Sources.Count);
        Assert.Equal("rider-1", plan.Sources[^1].Id);
        Assert.Equal(start.AddMinutes(-10), plan.MergedEvent.Timestamp.OccurredAtUtc);
        Assert.Equal(start.AddMinutes(8), plan.MergedEvent.EndedAtUtc);
        Assert.Equal("Rider", plan.MergedEvent.AppName);
        Assert.Equal(SourceKind.WindowActivity, plan.MergedEvent.Source);
        Assert.Null(plan.MergedEvent.MediaRef);

        // Texts are combined oldest→newest, so reports read the session in chronological order.
        Assert.Equal("迁移方案 v1\n迁移方案 v2\n迁移方案 v3", plan.MergedEvent.ExtractedText);
        Assert.Equal("4", plan.MergedEvent.Metadata[EventMergeMetadata.SourceCountKey]);
        Assert.Equal(
            "rider-4,rider-3,rider-2,rider-1",
            plan.MergedEvent.Metadata[EventMergeMetadata.SourceIdsKey]);
        Assert.Equal(
            (int)TimeSpan.FromMinutes(18).TotalSeconds,
            int.Parse(
                plan.MergedEvent.Metadata[EventMergeMetadata.SpanSecondsKey],
                CultureInfo.InvariantCulture));
    }

    [Fact]
    public void PlanAdjacentMerge_StopsAtDifferentAppEvenWhenTheSameAppResumesLater()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var events = new[]
        {
            Event("rider-new", start.AddMinutes(2), "Rider", "迁移方案"),
            Event("chrome", start.AddMinutes(1), "Chrome", "周会"),
            Event("rider-old", start, "Rider", "迁移方案")
        };

        var plan = CreateUseCase().PlanAdjacentMerge(events, "rider-new");

        Assert.Null(plan);
    }

    [Fact]
    public void PlanAdjacentMerge_StopsAtGapLimitAndDifferentSource()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var differentSource = new[]
        {
            Event("rider-2", start.AddMinutes(20), "Rider", "迁移方案"),
            Event("rider-file", start.AddMinutes(19), "Rider", "迁移方案.cs", source: SourceKind.FileActivity),
            Event("rider-1", start.AddMinutes(18), "Rider", "迁移方案")
        };
        var tooFarApart = new[]
        {
            Event("rider-2", start.AddMinutes(20), "Rider", "迁移方案"),
            Event("rider-1", start.AddMinutes(10), "Rider", "迁移方案")
        };

        Assert.Null(CreateUseCase().PlanAdjacentMerge(differentSource, "rider-2"));
        Assert.Null(CreateUseCase().PlanAdjacentMerge(tooFarApart, "rider-2"));
    }

    [Fact]
    public void PlanAdjacentMerge_UsesTheMostRestrictivePrivacyAndNewestTitle()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var events = new[]
        {
            Event("newer", start.AddMinutes(1), "Rider", "最新窗口", privacy: PrivacyLevel.PublicCloudRedacted),
            Event("older", start, "Rider", "旧窗口", privacy: PrivacyLevel.Excluded)
        };

        var plan = CreateUseCase().PlanAdjacentMerge(events, "older");

        Assert.NotNull(plan);
        Assert.Equal("最新窗口", plan!.MergedEvent.WindowTitle);
        Assert.Equal(PrivacyLevel.Excluded, plan.MergedEvent.Privacy);
    }

    private static TimelineUseCase CreateUseCase() =>
        new(new EmptyEventRepository(), new NullMediaStore(), new SystemClock());

    private static ActivityEvent Event(
        string id,
        DateTimeOffset at,
        string app,
        string title,
        string? text = null,
        DateTimeOffset? ended = null,
        SourceKind source = SourceKind.WindowActivity,
        PrivacyLevel privacy = PrivacyLevel.InternalNetworkAllowed) =>
        new(
            id,
            OccurredTimestamp.FromInstant(at, TimeZoneInfo.Utc),
            source,
            app,
            title,
            extractedText: text,
            privacy: privacy,
            endedAtUtc: ended);

    private sealed class EmptyEventRepository : IEventRepository
    {
        public Task AppendBatchAsync(IReadOnlyList<ActivityEvent> events, CancellationToken ct) => Task.CompletedTask;

        public Task AppendWithMediaBatchAsync(IReadOnlyList<EventWithMediaWrite> items, CancellationToken ct) => Task.CompletedTask;

        public async IAsyncEnumerable<ActivityEvent> QueryAsync(
            EventQuery query,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<ActivityEvent?> GetByIdAsync(string eventId, CancellationToken ct) => Task.FromResult<ActivityEvent?>(null);

        public Task<IReadOnlyList<DateOnly>> ListActiveDatesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DateOnly>>([]);

        public Task<bool> DeleteEventAsync(string eventId, CancellationToken ct) => Task.FromResult(false);

        public Task<int> PurgeDateAsync(DateOnly localDate, CancellationToken ct) => Task.FromResult(0);
    }

    private sealed class NullMediaStore : IMediaStore
    {
        public Task<ContentRef> PutAsync(ContentWriteRequest request, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<byte[]?> ReadDecryptedAsync(string contentId, CancellationToken ct) => Task.FromResult<byte[]?>(null);

        public Task<int> IncrementRefAsync(string contentId, CancellationToken ct) => Task.FromResult(0);

        public Task<int> DecrementRefAsync(string contentId, CancellationToken ct) => Task.FromResult(0);

        public Task<int> PurgeExpiredAsync(DateTimeOffset nowUtc, CancellationToken ct) => Task.FromResult(0);

        public Task<int> PurgeOverQuotaAsync(long maxBytes, CancellationToken ct) => Task.FromResult(0);
    }
}
