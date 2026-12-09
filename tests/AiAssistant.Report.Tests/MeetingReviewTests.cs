using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using AiAssistant.Processing;
using AiAssistant.Summarization;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiAssistant.Report.Tests;

[Trait("Category", "Unit")]
public sealed class MeetingReviewTests
{
    private static readonly DateOnly Date = new(2026, 12, 9);

    [Fact]
    public async Task ListMeetings_RequiresSustainedStrongEvidence_AndIgnoresPassingMentions()
    {
        var events = new List<ActivityEvent>
        {
            At("zoom_1", 9, 0, SourceKind.WindowActivity, "Zoom", "Zoom Meeting"),
            At("zoom_2", 9, 3, SourceKind.WindowActivity, "Zoom", "Zoom Meeting"),
            At("zoom_3", 9, 6, SourceKind.WindowActivity, "Zoom", "Zoom Meeting"),
            At("zoom_4", 9, 10, SourceKind.WindowActivity, "Zoom", "Zoom Meeting"),
            Transcript("tr_1", 9, 2, "先确认迁移范围。"),
            Transcript("tr_2", 9, 8, "回滚方案留到周五讨论。"),
            At("doc_1", 11, 0, SourceKind.WindowActivity, "WINWORD", "会议纪要.docx"),
            At("doc_2", 11, 10, SourceKind.WindowActivity, "WINWORD", "会议纪要.docx"),
            At("chat_1", 13, 0, SourceKind.WindowActivity, "ms-teams", "Chat | Bob"),
            At("chat_2", 13, 10, SourceKind.WindowActivity, "ms-teams", "Chat | Bob"),
            At("doc_browser_1", 17, 0, SourceKind.WindowActivity, "chrome", "Weekly meeting notes - Google Docs"),
            At("doc_browser_2", 17, 10, SourceKind.WindowActivity, "chrome", "Weekly meeting notes - Google Docs"),
            At("doc_cn_1", 18, 0, SourceKind.WindowActivity, "WINWORD", "视频会议安排.docx"),
            At("doc_cn_2", 18, 10, SourceKind.WindowActivity, "WINWORD", "视频会议安排.docx"),
            At("short_zoom", 15, 0, SourceKind.WindowActivity, "Zoom", "Zoom Meeting")
        };
        var service = CreateService(events, new ScriptedModelGateway("", operational: false));

        var meetings = await service.ListMeetingsAsync(Date);

        var meeting = Assert.Single(meetings);
        Assert.False(meeting.IsManual);
        Assert.Equal(11, meeting.Duration.TotalMinutes, 1);
        Assert.Equal(2, meeting.Transcripts.Count);
        Assert.Contains(meeting.Evidence, item => item.Source == SourceKind.MicrophoneAudio);
    }

    [Fact]
    public async Task ListMeetings_RecognizesBrowserMeetingHost_AndHonorsManualMarker()
    {
        var manualMetadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MeetingMetadata.ManualKey] = MeetingMetadata.ManualValue
        };
        var events = new List<ActivityEvent>
        {
            Browser("browser_1", 10, 0, "meet.google.com", "Weekly sync"),
            Browser("browser_2", 10, 6, "meet.google.com", "Weekly sync"),
            At("manual_1", 14, 0, SourceKind.WindowActivity, "Rider", "迁移方案") with
            {
                Metadata = manualMetadata
            }
        };
        var service = CreateService(events, new ScriptedModelGateway("", operational: false));

        var meetings = await service.ListMeetingsAsync(Date);

        Assert.Equal(2, meetings.Count);
        Assert.Contains(meetings, item => !item.IsManual && item.DetectionReasons.Any(reason => reason.Contains("meet.google.com", StringComparison.Ordinal)));
        var manual = Assert.Single(meetings, item => item.IsManual);
        Assert.Contains("用户手动标记", manual.DetectionReasons);
    }

    [Fact]
    public async Task Summarize_KeepsOnlyPointsWithResolvableEvidence()
    {
        var events = MeetingEvents();
        var model = new ScriptedModelGateway(
            """
            - 决定采用分阶段迁移 [E1]
            - 周五前补回滚演练 [E2]
            - 讨论了灰度范围 [E3]
            """);
        var service = CreateService(events, model);
        var meeting = Assert.Single(await service.ListMeetingsAsync(Date));

        var summary = await service.SummarizeAsync(meeting);

        Assert.False(summary.Degraded);
        Assert.Equal(3, summary.Points.Count);
        Assert.All(summary.Points, point =>
        {
            Assert.NotEmpty(point.Evidence);
            Assert.DoesNotContain("[E", point.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("[]", point.Text, StringComparison.Ordinal);
        });
        Assert.All(summary.Points.SelectMany(point => point.Evidence),
            evidence => Assert.Contains(meeting.Evidence, item => item.EventId == evidence.EventId));
        Assert.Equal(1, model.CompleteCalls);
    }

    [Fact]
    public async Task Summarize_SplitsPrefixedLinesIntoSeparatePoints()
    {
        var service = CreateService(
            MeetingEvents(),
            new ScriptedModelGateway(
                """
                讨论：确认了迁移范围 [E1]
                讨论：回滚演练安排在周五 [E2]
                待办：灰度先覆盖内部账号 [E3]
                """));
        var meeting = Assert.Single(await service.ListMeetingsAsync(Date));

        var summary = await service.SummarizeAsync(meeting);

        Assert.False(summary.Degraded);
        Assert.Equal(3, summary.Points.Count);
        Assert.StartsWith("讨论：", summary.Points[0].Text, StringComparison.Ordinal);
        Assert.StartsWith("待办：", summary.Points[2].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Summarize_RetriesOnceWhenModelReturnsTooFewPoints()
    {
        var model = new SequencedModelGateway(
            """
            讨论：确认了迁移范围 [E1]
            讨论：回滚演练安排在周五 [E2]
            """,
            """
            讨论：确认了迁移范围 [E1]
            讨论：回滚演练安排在周五 [E2]
            待办：灰度先覆盖内部账号 [E3]
            """);
        var service = CreateService(MeetingEvents(), model);
        var meeting = Assert.Single(await service.ListMeetingsAsync(Date));

        var summary = await service.SummarizeAsync(meeting);

        Assert.False(summary.Degraded);
        Assert.Equal(3, summary.Points.Count);
        Assert.Equal(2, model.CompleteCalls);
    }

    [Fact]
    public async Task Summarize_WithoutModel_ReturnsEmptyDegradedState()
    {
        var service = CreateService(MeetingEvents(), new ScriptedModelGateway("", operational: false));
        var meeting = Assert.Single(await service.ListMeetingsAsync(Date));

        var summary = await service.SummarizeAsync(meeting);

        Assert.True(summary.Degraded);
        Assert.Equal("model-unavailable", summary.DegradedReason);
        Assert.Empty(summary.Points);
    }

    [Fact]
    public async Task Summarize_RejectsUncitedModelOutput()
    {
        var service = CreateService(MeetingEvents(), new ScriptedModelGateway("- 决定采用分阶段迁移"));
        var meeting = Assert.Single(await service.ListMeetingsAsync(Date));

        var summary = await service.SummarizeAsync(meeting);

        Assert.True(summary.Degraded);
        Assert.Equal("uncited-model-output", summary.DegradedReason);
        Assert.Empty(summary.Points);
    }

    [Fact]
    public async Task ListMeetings_ManualMarkerOverridesAutomaticLabel()
    {
        var marked = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MeetingMetadata.ManualKey] = MeetingMetadata.ManualValue
        };
        var events = new List<ActivityEvent>
        {
            At("zoom_1", 9, 0, SourceKind.WindowActivity, "Zoom", "Zoom Meeting") with
            {
                Metadata = marked
            },
            At("zoom_2", 9, 6, SourceKind.WindowActivity, "Zoom", "Zoom Meeting")
        };
        var service = CreateService(events, new ScriptedModelGateway("", operational: false));

        var meeting = Assert.Single(await service.ListMeetingsAsync(Date));

        Assert.True(meeting.IsManual);
        Assert.Contains("用户手动标记", meeting.DetectionReasons);
        Assert.Contains("会议应用：Zoom", meeting.DetectionReasons);
    }

    [Fact]
    public async Task SyntheticSampleSet_MeetsPrecisionAndRecallTargets()
    {
        var events = new List<ActivityEvent>();
        for (var index = 0; index < 10; index++)
        {
            var start = 8 * 60 + index * 20;
            events.Add(AtMinutes($"positive_{index}_a", start, SourceKind.WindowActivity, "Zoom", "Zoom Meeting"));
            events.Add(AtMinutes($"positive_{index}_b", start + 6, SourceKind.WindowActivity, "Zoom", "Zoom Meeting"));
            events.Add(AtMinutes($"negative_{index}_a", start + 10, SourceKind.WindowActivity, "WINWORD", "会议纪要.docx"));
            events.Add(AtMinutes($"negative_{index}_b", start + 16, SourceKind.WindowActivity, "WINWORD", "会议纪要.docx"));
        }

        var service = CreateService(events, new ScriptedModelGateway("", operational: false));

        var meetings = await service.ListMeetingsAsync(Date);

        Assert.Equal(10, meetings.Count);
        Assert.All(meetings, meeting => Assert.Contains("Zoom", meeting.Title, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ListMeetings_DisappearsWhenItsEvidenceIsDeleted()
    {
        var repository = new MutableEventRepository(MeetingEvents());
        var service = new MeetingReviewService(
            repository,
            new ScriptedModelGateway("", operational: false),
            new SensitiveDataRedactor(),
            NullLogger<MeetingReviewService>.Instance);
        Assert.Single(await service.ListMeetingsAsync(Date));

        foreach (var item in repository.Events.Where(item => item.AppName == "Zoom").ToArray())
        {
            Assert.True(await repository.DeleteEventAsync(item.Id, CancellationToken.None));
        }

        Assert.Empty(await service.ListMeetingsAsync(Date));
    }

    private static MeetingReviewService CreateService(
        IReadOnlyList<ActivityEvent> events,
        IModelGateway model) =>
        new(
            new QueryableEventRepository(events),
            model,
            new SensitiveDataRedactor(),
            NullLogger<MeetingReviewService>.Instance);

    private static List<ActivityEvent> MeetingEvents() =>
    [
        At("zoom_1", 9, 0, SourceKind.WindowActivity, "Zoom", "Zoom Meeting"),
        Transcript("tr_1", 9, 2, "先确认迁移范围。"),
        At("zoom_2", 9, 6, SourceKind.WindowActivity, "Zoom", "Zoom Meeting"),
        Transcript("tr_2", 9, 8, "回滚方案留到周五讨论。"),
        At("zoom_3", 9, 12, SourceKind.WindowActivity, "Zoom", "Zoom Meeting"),
        Transcript("tr_3", 9, 14, "灰度先覆盖内部账号。")
    ];

    private static ActivityEvent At(
        string id,
        int hour,
        int minute,
        SourceKind source,
        string app,
        string title) =>
        new(
            id,
            OccurredTimestamp.FromInstant(
                new DateTimeOffset(2026, 12, 9, hour, minute, 0, TimeSpan.Zero),
                TimeZoneInfo.Utc),
            source,
            app,
            title);

    private static ActivityEvent AtMinutes(
        string id,
        int minutesFromMidnight,
        SourceKind source,
        string app,
        string title)
    {
        var at = new DateTimeOffset(2026, 12, 9, 0, 0, 0, TimeSpan.Zero).AddMinutes(minutesFromMidnight);
        return new ActivityEvent(
            id,
            OccurredTimestamp.FromInstant(at, TimeZoneInfo.Utc),
            source,
            app,
            title);
    }

    private static ActivityEvent Transcript(string id, int hour, int minute, string text) =>
        At(id, hour, minute, SourceKind.MicrophoneAudio, "会议转录", $"语音片段 {text.Length}s") with
        {
            ExtractedText = text
        };

    private static ActivityEvent Browser(string id, int hour, int minute, string host, string title) =>
        At(id, hour, minute, SourceKind.BrowserTab, "Chrome", title) with
        {
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["browser.host"] = host,
                ["browser.audible"] = "true"
            }
        };

    /// <summary>Returns the queued completions in order, repeating the last one.</summary>
    private sealed class SequencedModelGateway(params string[] completions) : IModelGateway
    {
        private int _index;

        public int CompleteCalls { get; private set; }

        public CapabilityState Capability =>
            CapabilityState.Supported(CapabilityKind.ModelGateway, "fake model");

        public string ChatModelId => "fake-chat";

        public string EmbeddingModelId => "fake-embedding";

        public Task<ModelCompletionResult> CompleteAsync(ModelCompletionRequest request, CancellationToken ct)
        {
            CompleteCalls++;
            var index = Math.Min(_index, completions.Length - 1);
            _index++;
            return Task.FromResult(new ModelCompletionResult(
                completions[index],
                ChatModelId,
                request.Tier,
                false,
                TimeSpan.Zero));
        }

        public Task<ModelEmbeddingResult> EmbedAsync(ModelEmbeddingRequest request, CancellationToken ct) =>
            Task.FromResult(new ModelEmbeddingResult(
                request.Inputs.Select(_ => new ReadOnlyMemory<float>([0.1f, 0.2f, 0.3f])).ToArray(),
                EmbeddingModelId,
                3));

        public Task<ModelCapabilitySnapshot> ProbeAsync(CancellationToken ct) =>
            Task.FromResult(new ModelCapabilitySnapshot(
                true,
                true,
                ChatModelId,
                EmbeddingModelId,
                ModelEndpointTier.LocalOffline,
                "ok"));
    }

    /// <summary>Minimal mutable repository for the deletion-cascade assertion.</summary>
    private sealed class MutableEventRepository(IEnumerable<ActivityEvent> events) : IEventRepository
    {
        private readonly HashSet<string> _deleted = new(StringComparer.Ordinal);

        public List<ActivityEvent> Events { get; } = [.. events];

        public Task AppendBatchAsync(IReadOnlyList<ActivityEvent> items, CancellationToken ct) =>
            Task.CompletedTask;

        public Task AppendWithMediaBatchAsync(IReadOnlyList<EventWithMediaWrite> items, CancellationToken ct) =>
            Task.CompletedTask;

        public async IAsyncEnumerable<ActivityEvent> QueryAsync(
            EventQuery query,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            var matches = Events.Where(item => !_deleted.Contains(item.Id));
            if (query.LocalDate is { } date)
            {
                matches = matches.Where(item => item.Timestamp.LocalDate == date);
            }

            if (query.Descending)
            {
                matches = matches
                    .OrderByDescending(item => item.Timestamp.OccurredAtUtc)
                    .ThenByDescending(item => item.Id, StringComparer.Ordinal);
            }

            foreach (var item in matches.Take(query.Limit))
            {
                ct.ThrowIfCancellationRequested();
                yield return item;
            }
        }

        public Task<ActivityEvent?> GetByIdAsync(string eventId, CancellationToken ct) =>
            Task.FromResult(_deleted.Contains(eventId)
                ? null
                : Events.FirstOrDefault(item => item.Id == eventId));

        public Task<IReadOnlyList<DateOnly>> ListActiveDatesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DateOnly>>(Events
                .Where(item => !_deleted.Contains(item.Id))
                .Select(item => item.Timestamp.LocalDate)
                .Distinct()
                .ToArray());

        public Task<bool> DeleteEventAsync(string eventId, CancellationToken ct) =>
            Task.FromResult(_deleted.Add(eventId));

        public Task<int> PurgeDateAsync(DateOnly localDate, CancellationToken ct) => Task.FromResult(0);
    }
}
