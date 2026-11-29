using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using AiAssistant.Application.Ports;
using AiAssistant.Application.UseCases;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using AiAssistant.Models;
using AiAssistant.Processing;
using AiAssistant.Scheduler;
using AiAssistant.Summarization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiAssistant.Report.Tests;

[Trait("Category", "Unit")]
public sealed class ReportGenerationTests
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 11, 20, 1, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Date = new(2026, 11, 20);

    [Fact]
    public void ActivitySegmenter_SplitsByInactivityGap_AndCountsApplications()
    {
        var events = new List<ActivityEvent>
        {
            Event("e1", BaseUtc, "Rider", "Main.cs"),
            Event("e2", BaseUtc.AddMinutes(3), "Rider", "Main.cs"),
            Event("e3", BaseUtc.AddMinutes(45), "Chrome", "Docs")
        };
        var segments = new ActivitySegmenter(TimeSpan.FromMinutes(12)).Segment(events);

        Assert.Equal(2, segments.Count);
        Assert.Equal(2, segments[0].Events.Count);
        Assert.Equal(2, segments[0].AppCounts["Rider"]);
        Assert.Equal(1, segments[1].AppCounts["Chrome"]);
    }

    [Fact]
    public void ReportJsonSchema_AcceptsFencedJson_AndRejectsIncompleteSchema()
    {
        const string valid = """
            ```json
            {"overview":"完成日报闭环","highlights":["接入模型"],"projects":[{"name":"AiAssistant","summary":"S5","durationMinutes":60}],"timeline":[{"time":"09:00","activity":"开发"}],"standup":{"yesterday":"S4","today":"S5","blockers":[]}}
            ```
            """;
        Assert.True(ReportJsonSchema.TryParse(valid, out var document, out _));
        Assert.Equal("完成日报闭环", document!.Overview);
        Assert.Equal("S5", document.Standup.Today);

        // The prompt tells the model to use empty strings/arrays for plans it cannot infer from
        // activity data, so an empty standup must not be treated as a schema violation
        // (regression: real local models returned an empty `today` and every retry was rejected).
        const string emptyStandup = """
            {"overview":"完成日报闭环","highlights":["接入模型"],"timeline":[{"time":"09:00","activity":"开发"}],"standup":{"yesterday":"","today":"","blockers":[]}}
            """;
        Assert.True(ReportJsonSchema.TryParse(emptyStandup, out var emptyDocument, out _));
        Assert.Equal(string.Empty, emptyDocument!.Standup.Today);

        Assert.False(ReportJsonSchema.TryParse("""{"overview":"x"}""", out _, out var error));
        Assert.Equal("schema-violation", error);
        Assert.False(ReportJsonSchema.TryParse("not json", out _, out error));
        Assert.Equal("no-json-object", error);
    }

    [Fact]
    public async Task Generator_MapReduceRetriesInvalidJson_AndCreatesVersionedReportsIdempotently()
    {
        var events = new InMemoryEventRepository(
        [
            Event("e1", BaseUtc, "Rider", "Main.cs", "实现模型网关"),
            Event("e2", BaseUtc.AddMinutes(5), "Rider", "Tests.cs", "编写测试")
        ]);
        var model = new ScriptedModelGateway();
        var reports = new InMemoryReportRepository();
        var runner = CreateRunner(events, model, reports);

        var first = await runner.GenerateAsync(new ReportJobRequest(Date, ReportTriggerSource.Manual), CancellationToken.None);
        Assert.True(first.Succeeded);
        Assert.Equal(1, first.Report!.Version);
        Assert.Contains("完成日报闭环", first.Report.Markdown, StringComparison.Ordinal);
        Assert.Contains("站会视图", first.Report.Markdown, StringComparison.Ordinal);
        Assert.Equal(2, model.ReduceCalls); // invalid first attempt + valid retry
        Assert.True(model.MapCalls >= 1);

        var skipped = await runner.GenerateAsync(new ReportJobRequest(Date, ReportTriggerSource.ScheduledDaily), CancellationToken.None);
        Assert.True(skipped.SkippedExisting);
        Assert.Equal(1, skipped.Report!.Version);
        Assert.Equal(2, model.ReduceCalls);

        var forced = await runner.GenerateAsync(
            new ReportJobRequest(Date, ReportTriggerSource.Manual, ForceOverwrite: true),
            CancellationToken.None);
        Assert.True(forced.Succeeded);
        Assert.Equal(2, forced.Report!.Version);
    }

    [Fact]
    public async Task Generator_AllInvalidModelOutputs_PersistsVerifiedStatisticsWithDegradedNotice()
    {
        var events = new InMemoryEventRepository([Event("e1", BaseUtc, "Rider", "Main.cs", "工作")]);
        var model = new ScriptedModelGateway { AlwaysInvalidReduce = true };
        var reports = new InMemoryReportRepository();
        var runner = CreateRunner(events, model, reports);

        var outcome = await runner.GenerateAsync(new ReportJobRequest(Date, ReportTriggerSource.Manual), CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.Equal("extractive", outcome.Report!.ModelId);
        Assert.Contains("模型摘要未能生成或验证", outcome.Report.Markdown, StringComparison.Ordinal);
        Assert.Contains("Main.cs", outcome.Report.Markdown, StringComparison.Ordinal);
        // 降级状态必须落进 StatsJson，UI 与 MCP 都从这一处读，不能只靠正文文案。
        Assert.Equal("degraded", ReportSummaryStatus.FromDailyStats(outcome.Report.StatsJson)!.State);
        Assert.Single(await reports.ListVersionsAsync(Date, CancellationToken.None));
    }

    [Fact]
    public async Task Generator_LateEntryAndClosedPeriodProduceNewVersionsEvenWithAnEarlierEventTime()
    {
        var items = new List<ActivityEvent> { Event("first", BaseUtc.AddHours(6), "Rider", "早上活动") };
        var reports = new InMemoryReportRepository();
        var clock = new MutableReportClock(BaseUtc.AddHours(12));
        var runner = CreateRunner(new InMemoryEventRepository(items), new ScriptedModelGateway(), reports, clock);
        var request = new ReportJobRequest(Date, ReportTriggerSource.Manual);

        var preview = (await runner.GenerateAsync(request, CancellationToken.None)).Report!;
        Assert.True(ReportEvidenceStamp.FromDailyStats(preview.StatsJson)!.IsPreview);
        clock.UtcNow = BaseUtc.AddDays(1);
        var closed = (await runner.GenerateAsync(request, CancellationToken.None)).Report!;
        Assert.Equal(2, closed.Version);
        Assert.False(ReportEvidenceStamp.FromDailyStats(closed.StatsJson)!.IsPreview);
        items.Add(Event("late", BaseUtc.AddHours(2), "Rider", "迟到入库的事项"));
        var refreshed = await runner.GenerateAsync(request, CancellationToken.None);
        Assert.Equal(3, refreshed.Report!.Version);
        Assert.Contains("迟到入库的事项", refreshed.Report.Markdown, StringComparison.Ordinal);
        Assert.True((await runner.GenerateAsync(request, CancellationToken.None)).SkippedExisting);
    }

    [Fact]
    public async Task Generator_PartialMapFailureDoesNotChangeFullStatisticsOrHideLateHours()
    {
        var items = Enumerable.Range(0, 28).Select(index => Event($"e{index}", BaseUtc.AddMinutes(index * 40),
            "Rider", $"工作事项-{index}")).ToArray();
        var failed = CreateRunner(new InMemoryEventRepository(items), new ScriptedModelGateway { FailMapCall = 2 }, new InMemoryReportRepository());
        var healthy = CreateRunner(new InMemoryEventRepository(items), new ScriptedModelGateway(), new InMemoryReportRepository());
        var request = new ReportJobRequest(Date, ReportTriggerSource.Manual);
        var report = (await failed.GenerateAsync(request, CancellationToken.None)).Report!;
        var full = (await healthy.GenerateAsync(request, CancellationToken.None)).Report!;
        using var failedStats = JsonDocument.Parse(report.StatsJson);
        using var healthyStats = JsonDocument.Parse(full.StatsJson);
        Assert.Equal(28, failedStats.RootElement.GetProperty("EventCount").GetInt32());
        Assert.Equal(28, failedStats.RootElement.GetProperty("SegmentCount").GetInt32());
        Assert.Equal(healthyStats.RootElement.GetProperty("ActiveMinutes").GetInt32(), failedStats.RootElement.GetProperty("ActiveMinutes").GetInt32());
        Assert.Contains("摘要缺口", report.Markdown, StringComparison.Ordinal);
        Assert.Contains("工作事项-27", report.Markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Generator_RendersCaptureGapMarkers_AggregatedByReason()
    {
        var items = new List<ActivityEvent>
        {
            Event("e1", BaseUtc, "Rider", "工作"),
            GapEvent("gap1", BaseUtc.AddMinutes(1), "overload", 12, BaseUtc, BaseUtc.AddMinutes(1)),
            GapEvent("gap2", BaseUtc.AddMinutes(30), "overload", 8, BaseUtc.AddMinutes(29), BaseUtc.AddMinutes(30)),
            GapEvent("gap3", BaseUtc.AddMinutes(40), "shutdown", 1, BaseUtc.AddMinutes(40), BaseUtc.AddMinutes(40))
        };
        var runner = CreateRunner(new InMemoryEventRepository(items), new ScriptedModelGateway(), new InMemoryReportRepository());

        var report = (await runner.GenerateAsync(new ReportJobRequest(Date, ReportTriggerSource.Manual), CancellationToken.None)).Report!;

        // 缺口标记写在 WindowTitle 里；判定必须命中，否则「缺口呈现在报告中」永远不成立。
        Assert.Equal(1, CountOccurrences(report.Markdown, "采集诊断（overload）"));
        Assert.Contains("影响样本 20 条", report.Markdown, StringComparison.Ordinal);
        Assert.Contains("采集诊断（shutdown）", report.Markdown, StringComparison.Ordinal);
        // 系统控制记录不计入活动事件数，但必须在统计行里单独交代。
        Assert.Contains("1 条活动（另有 3 条系统控制记录未计入）", report.Markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Generator_DoesNotAppendEmptyVersion_WhenEvidenceVanishedAfterDelete()
    {
        var items = new List<ActivityEvent> { Event("e1", BaseUtc, "Rider", "工作") };
        var reports = new InMemoryReportRepository();
        var runner = CreateRunner(new InMemoryEventRepository(items), new ScriptedModelGateway(), reports);
        var request = new ReportJobRequest(Date, ReportTriggerSource.Manual);

        var first = await runner.GenerateAsync(request, CancellationToken.None);
        Assert.NotNull(first.Report);

        // 删除竞态：existing 是删除提交前读到的陈旧值，而快照已经为空。
        items.Clear();
        var second = await runner.GenerateAsync(request, CancellationToken.None);

        Assert.True(second.SkippedExisting);
        Assert.Equal(first.Report!.Id, second.Report!.Id);
        Assert.Single(await reports.ListVersionsAsync(Date, CancellationToken.None));
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        for (var index = text.IndexOf(value, StringComparison.Ordinal);
             index >= 0;
             index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    private static ActivityEvent GapEvent(
        string id, DateTimeOffset at, string reason, int count, DateTimeOffset first, DateTimeOffset last) =>
        new(
            id,
            OccurredTimestamp.FromInstant(at, TimeZoneInfo.Utc),
            SourceKind.SystemControl,
            "AiAssistant",
            CaptureGapMetadata.Title,
            privacy: PrivacyLevel.LocalOnly,
            metadata: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [CaptureGapMetadata.Reason] = reason,
                [CaptureGapMetadata.Count] = count.ToString(CultureInfo.InvariantCulture),
                [CaptureGapMetadata.FirstUtc] = first.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                [CaptureGapMetadata.LastUtc] = last.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
            });

    private sealed class MutableReportClock(DateTimeOffset initial) : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = initial;
        public TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private static ReportGenerationRunner CreateRunner(
        IEventRepository events,
        IModelGateway model,
        IReportRepository reports,
        IClock? clock = null) =>
        new(
            events,
            model,
            reports,
            clock ?? new MutableReportClock(BaseUtc.AddDays(1)),
            new SensitiveDataRedactor(),
            new ReportGenerationOptions { MaxStructuredRetries = 1 },
            NullLogger<ReportGenerationRunner>.Instance);

    private static ActivityEvent Event(string id, DateTimeOffset at, string app, string title, string? text = null) =>
        new(
            id,
            OccurredTimestamp.FromInstant(at, TimeZoneInfo.Utc),
            SourceKind.WindowActivity,
            app,
            title,
            extractedText: text);

    private sealed class ScriptedModelGateway : IModelGateway
    {
        public int MapCalls { get; private set; }
        public int ReduceCalls { get; private set; }
        public bool AlwaysInvalidReduce { get; init; }
        public int FailMapCall { get; init; }
        public CapabilityState Capability => CapabilityState.Supported(CapabilityKind.AccessibilityText, "fake model");
        public string ChatModelId => "gemma4:12b";
        public string EmbeddingModelId => "embeddinggemma-2:740m";

        public Task<ModelCompletionResult> CompleteAsync(ModelCompletionRequest request, CancellationToken ct)
        {
            if (request.Purpose == "report-map")
            {
                MapCalls++;
                if (MapCalls == FailMapCall)
                {
                    throw new InvalidOperationException("test map failure");
                }

                return Task.FromResult(Result("完成模型网关与日报面板开发。"));
            }

            ReduceCalls++;
            var invalid = AlwaysInvalidReduce || ReduceCalls == 1;
            var text = invalid
                ? "这不是 JSON"
                : """
                  {"overview":"完成日报闭环","highlights":["接入模型网关","完成版本化日报"],"projects":[{"name":"AiAssistant","summary":"S5","durationMinutes":120}],"timeline":[{"time":"09:00","activity":"开发"}],"standup":{"yesterday":"S4","today":"S5 联调","blockers":[]}}
                  """;
            return Task.FromResult(Result(text));
        }

        public Task<ModelEmbeddingResult> EmbedAsync(ModelEmbeddingRequest request, CancellationToken ct) =>
            Task.FromResult(new ModelEmbeddingResult([], "embeddinggemma-2:740m", 0));

        public Task<ModelCapabilitySnapshot> ProbeAsync(CancellationToken ct) =>
            Task.FromResult(new ModelCapabilitySnapshot(true, true, "gemma4:12b", "embeddinggemma-2:740m", ModelEndpointTier.LocalOffline, "ok"));

        private static ModelCompletionResult Result(string text) =>
            new(text, "gemma4:12b", ModelEndpointTier.LocalOffline, false, TimeSpan.Zero);
    }

    private sealed class InMemoryEventRepository(IReadOnlyList<ActivityEvent> events) : IEventRepository
    {
        public Task AppendBatchAsync(IReadOnlyList<ActivityEvent> items, CancellationToken ct) => Task.CompletedTask;
        public Task AppendWithMediaBatchAsync(IReadOnlyList<EventWithMediaWrite> items, CancellationToken ct) => Task.CompletedTask;

        public async IAsyncEnumerable<ActivityEvent> QueryAsync(
            EventQuery query,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            foreach (var item in events.Where(item => query.LocalDate is null || item.Timestamp.LocalDate == query.LocalDate))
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

    private sealed class InMemoryReportRepository : IReportRepository
    {
        private readonly List<DailyReport> _reports = [];

        public Task<DailyReport?> GetLatestAsync(DateOnly localDate, CancellationToken ct) =>
            Task.FromResult(_reports.Where(report => report.LocalDate == localDate)
                .OrderByDescending(report => report.Version)
                .FirstOrDefault());

        public Task<IReadOnlyList<DailyReport>> ListVersionsAsync(DateOnly localDate, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DailyReport>>(_reports.Where(report => report.LocalDate == localDate)
                .OrderByDescending(report => report.Version)
                .ToArray());

        public Task<DailyReport> AppendAsync(
            DateOnly localDate,
            string markdown,
            string statsJson,
            string modelId,
            ModelEndpointTier endpointTier,
            bool redactionApplied,
            ReportTriggerSource triggerSource,
            DateTimeOffset generatedAtUtc,
            CancellationToken ct)
        {
            var version = _reports.Where(report => report.LocalDate == localDate)
                .Select(report => report.Version)
                .DefaultIfEmpty(0)
                .Max() + 1;
            var report = new DailyReport(
                $"rpt_{version}",
                localDate,
                version,
                markdown,
                statsJson,
                modelId,
                endpointTier,
                redactionApplied,
                triggerSource,
                generatedAtUtc);
            _reports.Add(report);
            return Task.FromResult(report);
        }
    }
}

[Trait("Category", "Unit")]
public sealed class ReportWorkerTests
{
    private static readonly DateOnly TargetDate = new(2026, 11, 19);
    private static readonly DateTimeOffset LocalMorning = new(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Worker_Startup_GeneratesPreviousDayReport_WhenActivityExists()
    {
        var queue = new FakeReportQueue();
        var runner = new FakeRunner();
        var reports = new InMemoryReportRepository();
        var events = new FakeEventRepository(
            [Event("e1", new DateTimeOffset(2026, 11, 19, 10, 0, 0, TimeSpan.Zero))]);
        var worker = CreateWorker(queue, runner, reports, events, new FixedClock(LocalMorning));

        await worker.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => queue.Jobs.Count > 0 && runner.Calls > 0 &&
            queue.Jobs.All(job => job.Status is ReportJobStatus.Completed or ReportJobStatus.SkippedAlreadyExists));
        await worker.DisposeAsync();

        var job = Assert.Single(queue.Jobs);
        Assert.Equal(TargetDate, job.TargetDate);
        Assert.Equal(ReportTriggerSource.StartupCatchUp, job.TriggerSource);
        Assert.False(job.ForceOverwrite);
        Assert.Equal(1, runner.Calls);
    }

    [Fact]
    public async Task Worker_GenerationThrows_PutsJobBackToPending_InsteadOfLeavingItRunning()
    {
        var queue = new FakeReportQueue();
        var runner = new FakeRunner { ThrowOnGenerate = true };
        var events = new FakeEventRepository(
            [Event("e1", new DateTimeOffset(2026, 11, 19, 10, 0, 0, TimeSpan.Zero))]);
        var worker = CreateWorker(queue, runner, new InMemoryReportRepository(), events, new FixedClock(LocalMorning));

        await worker.StartAsync(CancellationToken.None);
        // 有界重试耗尽后进入 Failed；回归点是它绝不能停在 Running（那会让该日期被永久去重）。
        await WaitUntilAsync(() => queue.Jobs.Count > 0 && queue.Jobs[0].Status == ReportJobStatus.Failed);
        await worker.DisposeAsync();

        var job = Assert.Single(queue.Jobs);
        Assert.Equal(ReportJobStatus.Failed, job.Status);
        Assert.NotNull(job.LastError);
        Assert.Contains("InvalidOperationException", job.LastError!, StringComparison.Ordinal);
        Assert.True(
            queue.ClaimCalls >= ReportJob.MaxAttempts,
            $"job should be retried up to MaxAttempts, claims={queue.ClaimCalls}");
    }

    [Fact]
    public async Task Worker_ProgressSubscriberThrows_JobStillCompletes()
    {
        var queue = new FakeReportQueue();
        var runner = new FakeRunner();
        var events = new FakeEventRepository(
            [Event("e1", new DateTimeOffset(2026, 11, 19, 10, 0, 0, TimeSpan.Zero))]);
        var worker = CreateWorker(queue, runner, new InMemoryReportRepository(), events, new FixedClock(LocalMorning));

        // 模拟窗口已关闭、Dispatcher 已停止的 UI 订阅者。
        worker.ProgressChanged += (_, _) => throw new InvalidOperationException("ui dispatcher is gone");

        await worker.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => queue.Jobs.Count > 0 && queue.Jobs[0].Status == ReportJobStatus.Completed);
        await worker.DisposeAsync();

        Assert.Equal(ReportJobStatus.Completed, Assert.Single(queue.Jobs).Status);
    }

    [Fact]
    public async Task Worker_Startup_ChecksPreviousDayBeforeConfiguredTime()
    {
        var queue = new FakeReportQueue();
        var runner = new FakeRunner();
        var events = new FakeEventRepository(
            [Event("e1", new DateTimeOffset(2026, 11, 19, 10, 0, 0, TimeSpan.Zero))]);
        // 00:10 is before the 00:30 scheduled time, so only the startup check can enqueue.
        var clock = new FixedClock(new DateTimeOffset(2026, 11, 20, 0, 10, 0, TimeSpan.Zero));
        var worker = CreateWorker(queue, runner, new InMemoryReportRepository(), events, clock);

        await worker.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => queue.Jobs.Count > 0 && runner.Calls > 0);
        await worker.DisposeAsync();

        var job = Assert.Single(queue.Jobs);
        Assert.Equal(TargetDate, job.TargetDate);
        Assert.Equal(ReportTriggerSource.StartupCatchUp, job.TriggerSource);
    }

    [Fact]
    public async Task Worker_Startup_SkipsReport_WhenDateHasNoActivity()
    {
        var queue = new FakeReportQueue();
        var runner = new FakeRunner();
        var worker = CreateWorker(
            queue,
            runner,
            new InMemoryReportRepository(),
            new FakeEventRepository([]),
            new FixedClock(LocalMorning));

        await worker.StartAsync(CancellationToken.None);
        await Task.Delay(200);
        await worker.DisposeAsync();

        Assert.Empty(queue.Jobs);
        Assert.Equal(0, runner.Calls);
    }

    [Fact]
    public async Task Worker_Startup_QueuesNormalRefresh_WhenLateEventOccurredBeforeLatestReport()
    {
        var reportTime = new DateTimeOffset(2026, 11, 19, 18, 0, 0, TimeSpan.Zero);
        var queue = new FakeReportQueue();
        var runner = new FakeRunner();
        var original = Event("e1", reportTime.AddHours(-2));
        var reports = new InMemoryReportRepository([Report(TargetDate, reportTime, original)]);
        var events = new FakeEventRepository([original, Event("late", reportTime.AddHours(-3))]);
        var worker = CreateWorker(queue, runner, reports, events, new FixedClock(LocalMorning));

        await worker.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => queue.Jobs.Count > 0 && runner.Calls > 0 &&
            queue.Jobs.All(job => job.Status is ReportJobStatus.Completed or ReportJobStatus.SkippedAlreadyExists));
        await worker.DisposeAsync();

        var job = Assert.Single(queue.Jobs);
        Assert.False(job.ForceOverwrite);
        Assert.Equal(ReportTriggerSource.StartupCatchUp, job.TriggerSource);
    }

    [Fact]
    public async Task Worker_Startup_SkipsRegeneration_WhenEvidenceMatches()
    {
        var reportTime = new DateTimeOffset(2026, 11, 19, 21, 0, 0, TimeSpan.Zero);
        var queue = new FakeReportQueue();
        var runner = new FakeRunner();
        var original = Event("e1", reportTime.AddHours(-1));
        var reports = new InMemoryReportRepository([Report(TargetDate, reportTime, original)]);
        var events = new FakeEventRepository([original]);
        var worker = CreateWorker(queue, runner, reports, events, new FixedClock(LocalMorning));

        await worker.StartAsync(CancellationToken.None);
        await Task.Delay(200);
        await worker.DisposeAsync();

        Assert.Empty(queue.Jobs);
        Assert.Equal(0, runner.Calls);
    }

    [Fact]
    public async Task Worker_RechecksPreviousDay_AndQueuesLateEvidenceAfterThrottle()
    {
        var queue = new FakeReportQueue();
        var runner = new FakeRunner();
        var original = Event("original", LocalMorning.AddDays(-1));
        var late = Event("late", LocalMorning.AddDays(-1).AddHours(-1));
        var reports = new InMemoryReportRepository([Report(TargetDate, LocalMorning, original)]);
        var events = new FakeEventRepository([original]);
        var clock = new FixedClock(LocalMorning);
        await using var worker = CreateWorker(queue, runner, reports, events, clock);

        await worker.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => events.SnapshotReads == 1);
        events.SetEvents([original, late]);
        clock.Advance(TimeSpan.FromMinutes(4));
        await WaitUntilAsync(() => events.SnapshotReads == 2);
        Assert.Equal(1, events.ReadsFor(TargetDate, TargetDate));
        Assert.Empty(queue.Jobs);

        clock.Advance(TimeSpan.FromMinutes(1));
        await WaitUntilAsync(() => queue.Jobs.Any(job => job.Status == ReportJobStatus.Completed));
        var job = Assert.Single(queue.Jobs);
        Assert.Equal(TargetDate, job.TargetDate);
        Assert.Equal(ReportTriggerSource.ScheduledDaily, job.TriggerSource);
        Assert.False(job.ForceOverwrite);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Worker_RetriesCheckAcrossMidnight_WhenReadOrEnqueueFails(bool failEnqueue, bool dueAtMidnight)
    {
        var beforeMidnight = new DateTimeOffset(2026, 11, 20, 23, 59, 0, TimeSpan.Zero);
        var yesterday = Event("yesterday", beforeMidnight.AddDays(-1));
        var today = Event("today", beforeMidnight.AddHours(-2));
        var attempts = 0;
        var queue = new FakeReportQueue { BeforeEnqueue = failEnqueue ? FailFirstAttempt : null };
        var events = new FakeEventRepository([yesterday, today]);
        if (!failEnqueue)
        {
            events.BeforeSnapshot = (from, _) => FailFirstAttempt(from);
        }

        var clock = new FixedClock(beforeMidnight);
        var settings = new ReportScheduleSettings(dueAtMidnight ? TimeOnly.MinValue : new TimeOnly(0, 30), Enabled: true);
        await using var worker = CreateWorker(queue, new FakeRunner(), new InMemoryReportRepository(), events, clock, settings: settings);
        await worker.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => Volatile.Read(ref attempts) == 1);
        Assert.Empty(queue.Jobs);

        // 到零点时旧目标须重试，不论最新目标此时是否到期。
        clock.Advance(TimeSpan.FromMinutes(1));
        await WaitUntilAsync(() => queue.Jobs.Count(job => job.Status == ReportJobStatus.Completed) == (dueAtMidnight ? 2 : 1));
        var retry = Assert.Single(queue.Jobs, job => job.TargetDate == yesterday.Timestamp.LocalDate);
        Assert.Equal(ReportTriggerSource.StartupCatchUp, retry.TriggerSource);
        Assert.False(retry.ForceOverwrite);
        Assert.Equal(dueAtMidnight ? 1 : 0, events.ReadsFor(today.Timestamp.LocalDate, today.Timestamp.LocalDate));

        void FailFirstAttempt(DateOnly target)
        {
            if (target == yesterday.Timestamp.LocalDate && Interlocked.Increment(ref attempts) == 1)
            {
                throw new IOException("测试用瞬时故障");
            }
        }
    }

    [Fact]
    public async Task Worker_RefreshesTwoDayOldReport_WhenLateEvidenceArrivesAfterItsFirstCheck()
    {
        var original = Event("original", LocalMorning.AddDays(-2));
        var late = Event("late", original.Timestamp.OccurredAtUtc.AddHours(-1));
        var date = original.Timestamp.LocalDate;
        var queue = new FakeReportQueue();
        var events = new FakeEventRepository([original]);
        var clock = new FixedClock(LocalMorning);
        var reports = new InMemoryReportRepository([Report(date, LocalMorning, original)]);
        await using var worker = CreateWorker(queue, new FakeRunner(), reports, events, clock);

        await worker.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => events.SnapshotReads == 1);
        clock.Advance(TimeSpan.FromMinutes(1));
        await WaitUntilAsync(() => events.ReadsFor(date, date) == 1);
        Assert.Empty(queue.Jobs);
        events.SetEvents([original, late]);

        // 补查每次只读取一个早期周期；已成功检查的旧周期按小时复查。
        for (var offset = 3; offset <= 7; offset++)
        {
            var older = DateOnly.FromDateTime(LocalMorning.DateTime).AddDays(-offset);
            clock.Advance(TimeSpan.FromMinutes(1));
            await WaitUntilAsync(() => events.ReadsFor(older, older) == 1);
        }

        Assert.Equal(1, events.ReadsFor(date, date));
        Assert.Empty(queue.Jobs);
        clock.Advance(TimeSpan.FromHours(1));
        await WaitUntilAsync(() => queue.Jobs.Any(job => job.Status == ReportJobStatus.Completed));
        var job = Assert.Single(queue.Jobs);
        Assert.Equal(date, job.TargetDate);
        Assert.Equal(ReportTriggerSource.ScheduledDaily, job.TriggerSource);
        Assert.False(job.ForceOverwrite);
    }

    [Fact]
    public async Task Worker_StartupAndManualQueue_DoNotWaitForEvidenceRead()
    {
        var queue = new FakeReportQueue();
        var events = new FakeEventRepository([]);
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        events.WaitBeforeSnapshot = (_, ct) =>
        {
            readStarted.TrySetResult();
            return unblock.Task.WaitAsync(ct);
        };
        await using var worker = CreateWorker(
            queue, new FakeRunner(), new InMemoryReportRepository(), events, new FixedClock(LocalMorning));
        var startup = worker.StartAsync(CancellationToken.None);
        try
        {
            await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(4));
            await startup.WaitAsync(TimeSpan.FromSeconds(4));
            await queue.EnqueueAsync(new ReportJobRequest(TargetDate, ReportTriggerSource.Manual, false), CancellationToken.None);
            await WaitUntilAsync(() => queue.Jobs.Any(job => job.Status == ReportJobStatus.Completed));
        }
        finally
        {
            unblock.TrySetResult();
        }
    }

    [Fact]
    public async Task Worker_CoalescesLateEvidence_UntilQuietPeriodElapses()
    {
        var queue = new FakeReportQueue();
        var runner = new FakeRunner();
        var original = Event("e1", new DateTimeOffset(2026, 11, 19, 8, 0, 0, TimeSpan.Zero));
        var late = Event("late", new DateTimeOffset(2026, 11, 19, 7, 0, 0, TimeSpan.Zero));
        var reports = new InMemoryReportRepository([Report(TargetDate, LocalMorning, original)]);
        var events = new FakeEventRepository([original, late])
        {
            ChangeToken = new EventChangeToken(2, 2, "2026-11-19T08:00:00.0000000+00:00")
        };
        var clock = new FixedClock(LocalMorning);
        await using var worker = CreateWorker(queue, runner, reports, events, clock);

        await worker.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => events.SnapshotReads > 0);
        await Task.Delay(150);

        // 证据刚发生变化：先等一个静默期，避免迟到数据每 5 分钟长出一个新版本。
        Assert.Empty(queue.Jobs);

        clock.Advance(TimeSpan.FromMinutes(5));
        await WaitUntilAsync(() => queue.Jobs.Count > 0);

        var job = Assert.Single(queue.Jobs);
        Assert.Equal(TargetDate, job.TargetDate);
        Assert.False(job.ForceOverwrite);
    }

    [Fact]
    public async Task Worker_QueuesImmediately_WhenLatestVersionIsStale()
    {
        var queue = new FakeReportQueue();
        var runner = new FakeRunner();
        var original = Event("e1", new DateTimeOffset(2026, 11, 19, 8, 0, 0, TimeSpan.Zero));
        var late = Event("late", new DateTimeOffset(2026, 11, 19, 7, 0, 0, TimeSpan.Zero));
        // 上一个版本是隔夜生成的：启动补查不能被静默期拖后。
        var reports = new InMemoryReportRepository([Report(TargetDate, LocalMorning.AddHours(-15), original)]);
        var events = new FakeEventRepository([original, late])
        {
            ChangeToken = new EventChangeToken(2, 2, "2026-11-19T08:00:00.0000000+00:00")
        };
        await using var worker = CreateWorker(queue, runner, reports, events, new FixedClock(LocalMorning));

        await worker.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => queue.Jobs.Count > 0);

        var job = Assert.Single(queue.Jobs);
        Assert.Equal(TargetDate, job.TargetDate);
        Assert.Equal(ReportTriggerSource.StartupCatchUp, job.TriggerSource);
    }

    [Fact]
    public async Task Worker_DoesNotQueueEmptyVersion_WhenPreviousDayEvidenceIsGone()
    {
        var queue = new FakeReportQueue();
        var runner = new FakeRunner();
        var reports = new InMemoryReportRepository([Report(TargetDate, LocalMorning, Event("removed", LocalMorning.AddDays(-1)))]);
        var events = new FakeEventRepository([]);
        await using var worker = CreateWorker(queue, runner, reports, events, new FixedClock(LocalMorning));

        await worker.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => events.SnapshotReads > 0);
        await Task.Delay(150);

        // 没有证据可写时不得入队：否则删除竞态或媒体清理会让已删日期重新长出一份空报告。
        Assert.Empty(queue.Jobs);
        Assert.Equal(0, runner.Calls);
    }

    [Fact]
    public async Task Worker_ScheduledCheck_TargetsPreviousDayAtConfiguredTime()
    {
        var queue = new FakeReportQueue();
        var runner = new FakeRunner();
        var events = new FakeEventRepository(
            [Event("e1", new DateTimeOffset(2026, 11, 19, 10, 0, 0, TimeSpan.Zero))]);
        var clock = new FixedClock(new DateTimeOffset(2026, 11, 20, 0, 30, 0, TimeSpan.Zero));
        var worker = CreateWorker(
            queue,
            runner,
            new InMemoryReportRepository(),
            events,
            clock,
            new ReportScheduleOptions
            {
                EnableStartupCatchUp = false,
                PollInterval = TimeSpan.FromMilliseconds(10)
            });

        await worker.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => queue.Jobs.Count > 0 && runner.Calls > 0);
        await worker.DisposeAsync();

        var job = Assert.Single(queue.Jobs);
        Assert.Equal(TargetDate, job.TargetDate);
        Assert.Equal(ReportTriggerSource.ScheduledDaily, job.TriggerSource);
    }

    [Fact]
    public async Task Worker_AutomaticChecks_SkipWhenDisabled()
    {
        var queue = new FakeReportQueue();
        var runner = new FakeRunner();
        var events = new FakeEventRepository(
            [Event("e1", new DateTimeOffset(2026, 11, 19, 10, 0, 0, TimeSpan.Zero))]);
        var worker = CreateWorker(
            queue,
            runner,
            new InMemoryReportRepository(),
            events,
            new FixedClock(LocalMorning),
            settings: new ReportScheduleSettings(new TimeOnly(0, 30), Enabled: false));

        await worker.StartAsync(CancellationToken.None);
        await Task.Delay(200);
        await worker.DisposeAsync();

        Assert.Empty(queue.Jobs);
        Assert.Equal(0, runner.Calls);
    }

    [Fact]
    public async Task Worker_StartupCatchUp_QueuesMissedWeeklyReport()
    {
        var queue = new FakeReportQueue();
        var runner = new FakeRunner();
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
        var weeklyRepository = new InMemoryWeeklyRepository();
        var events = new FakeEventRepository(
            [Event("e1", new DateTimeOffset(2026, 11, 26, 10, 0, 0, TimeSpan.Zero))]);
        var weekly = new WeeklyReportUseCase(
            new RangeReportUseCase(new SnapshotRangeReportService(), clock),
            weeklyRepository,
            clock,
            events);
        var worker = CreateWorker(
            queue,
            runner,
            new InMemoryReportRepository(),
            events,
            clock,
            settings: new ReportScheduleSettings(
                new TimeOnly(0, 30),
                Enabled: true,
                WeeklyEnabled: true,
                DayOfWeek.Sunday,
                new TimeOnly(18, 0)),
            weekly: weekly);

        await worker.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => queue.Jobs.Any(job => job.Status == ReportJobStatus.Completed));
        await worker.DisposeAsync();

        var job = Assert.Single(queue.Jobs);
        Assert.Equal(ReportJobKind.Weekly, job.Kind);
        Assert.Equal(new DateOnly(2026, 11, 23), job.TargetDate);
        Assert.Equal(ReportTriggerSource.StartupCatchUp, job.TriggerSource);
        Assert.Equal(ReportJobStatus.Completed, job.Status);
    }

    [Fact]
    public async Task Worker_WeeklyOnly_RechecksRecentWeeksAfterConfiguredTime_WithoutScanningOlderHistory()
    {
        var monday = new DateTimeOffset(2026, 11, 30, 7, 59, 0, TimeSpan.Zero);
        var weekStart = DateOnly.FromDateTime(monday.DateTime).AddDays(-7);
        var priorWeek = weekStart.AddDays(-7);
        var oldActivity = Event("outside-window", monday.AddDays(-29));
        var queue = new FakeReportQueue();
        var clock = new FixedClock(monday);
        var events = new FakeEventRepository([oldActivity, Event("latest-week", monday.AddDays(-1))]);
        var repository = new InMemoryWeeklyRepository();
        var weekly = new WeeklyReportUseCase(new RangeReportUseCase(new SnapshotRangeReportService(), clock), repository, clock, events);
        var runner = new FakeRunner();
        await using var worker = CreateWorker(queue, runner, new InMemoryReportRepository(), events, clock,
            settings: new ReportScheduleSettings(new TimeOnly(0, 30), false, true, DayOfWeek.Monday, new TimeOnly(8, 0)),
            weekly: weekly);

        await worker.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => events.ReadsFor(priorWeek, priorWeek.AddDays(6)) == 1);
        Assert.Equal(0, events.ReadsFor(weekStart, weekStart.AddDays(6)));
        Assert.Empty(queue.Jobs);

        events.SetEvents([oldActivity, Event("latest-week", monday.AddDays(-1)), Event("late-prior-week", monday.AddDays(-8))]);
        clock.Advance(TimeSpan.FromMinutes(1));
        await WaitUntilAsync(() => queue.Jobs.Any(job => job.Status == ReportJobStatus.Completed));
        Assert.Equal(weekStart, Assert.Single(queue.Jobs).TargetDate);
        Assert.Equal(ReportTriggerSource.ScheduledWeekly, Assert.Single(queue.Jobs).TriggerSource);
        await WaitUntilAsync(() => events.ReadsFor(weekStart.AddDays(-14), weekStart.AddDays(-8)) == 1);

        // 上次到期周交接到历史窗口，旧证据仍会被检查；最老的窗口外活动不触发补建。
        clock.Advance(TimeSpan.FromHours(1));
        await WaitUntilAsync(() => events.ReadsFor(weekStart.AddDays(-21), weekStart.AddDays(-15)) > 0);
        clock.Advance(TimeSpan.FromMinutes(1));
        await WaitUntilAsync(() => queue.Jobs.Count(job => job.Status == ReportJobStatus.Completed) == 2);
        Assert.Equal(priorWeek, queue.Jobs[1].TargetDate);
        Assert.All(queue.Jobs, job =>
        {
            Assert.Equal(ReportJobKind.Weekly, job.Kind);
            Assert.False(job.ForceOverwrite);
        });
        Assert.Equal(0, runner.Calls);
        Assert.Equal(0, events.ReadsFor(weekStart.AddDays(-28), weekStart.AddDays(-22)));
        Assert.Equal(0, events.ReadsFor(weekStart.AddDays(6), weekStart.AddDays(6)));
    }

    [Fact]
    public async Task Worker_StartupCatchUp_SkipsWeekThatAlreadyHasMatchingReport()
    {
        var queue = new FakeReportQueue();
        var runner = new FakeRunner();
        var clock = new FixedClock(new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.Zero));
        var weekStart = new DateOnly(2026, 11, 23);
        var weeklyRepository = new InMemoryWeeklyRepository();
        var events = new FakeEventRepository(
            [Event("e1", new DateTimeOffset(2026, 11, 26, 10, 0, 0, TimeSpan.Zero))]);
        var weekly = new WeeklyReportUseCase(
            new RangeReportUseCase(new SnapshotRangeReportService(), clock),
            weeklyRepository,
            clock,
            events);
        await weekly.GenerateAsync(weekStart, forceOverwrite: false, ReportTriggerSource.Manual);
        var worker = CreateWorker(
            queue,
            runner,
            new InMemoryReportRepository(),
            events,
            clock,
            settings: new ReportScheduleSettings(
                new TimeOnly(0, 30),
                Enabled: true,
                WeeklyEnabled: true,
                DayOfWeek.Sunday,
                new TimeOnly(18, 0)),
            weekly: weekly);

        await worker.StartAsync(CancellationToken.None);
        await Task.Delay(150);
        await worker.DisposeAsync();

        Assert.Empty(queue.Jobs);
    }

    [Fact]
    public async Task Worker_SundaySchedule_FinalizesAtMondayMidnightAndRefreshesOnLateEvidence()
    {
        var sundayEvening = new DateTimeOffset(2026, 11, 29, 18, 0, 0, TimeSpan.Zero);
        var sunday = DateOnly.FromDateTime(sundayEvening.DateTime);
        var weekStart = sunday.AddDays(-6);
        var original = Event("original", sundayEvening.AddHours(-5));
        var endOfSunday = Event("end-of-sunday", sundayEvening.AddHours(5));
        var late = Event("late", sundayEvening.AddHours(-7));
        var events = new FakeEventRepository([original]);
        var clock = new FixedClock(sundayEvening);
        var queue = new FakeReportQueue();
        var repository = new InMemoryWeeklyRepository();
        var service = new SnapshotRangeReportService();
        var weekly = new WeeklyReportUseCase(new RangeReportUseCase(service, clock), repository, clock, events);
        var preview = await weekly.GenerateAsync(sunday, forceOverwrite: false, ReportTriggerSource.Manual);
        Assert.True(Assert.IsType<ReportEvidenceStamp>(WeeklyReportUseCase.ToRangeReport(preview)?.Evidence).IsPreview);
        Assert.Equal(1, events.SnapshotReads);

        await using var worker = CreateWorker(
            queue,
            new FakeRunner(),
            new InMemoryReportRepository(),
            events,
            clock,
            settings: new ReportScheduleSettings(new TimeOnly(0, 30), false, true, DayOfWeek.Sunday, new TimeOnly(18, 0)),
            weekly: weekly);
        await worker.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => events.ReadsFor(weekStart.AddDays(-7), sunday.AddDays(-7)) > 0);
        Assert.Empty(queue.Jobs);
        Assert.Single(repository.Reports);

        events.SetEvents([original, endOfSunday]);
        clock.Advance(TimeSpan.FromHours(6));
        await WaitUntilAsync(() => queue.Jobs.Count(job => job.Status == ReportJobStatus.Completed) == 1);
        var finalized = WeeklyReportUseCase.ToRangeReport(repository.Reports[1]);
        Assert.NotNull(finalized);
        Assert.False(Assert.IsType<ReportEvidenceStamp>(finalized.Evidence).IsPreview);
        Assert.Equal(2, finalized.TotalEvents);
        Assert.Equal(sunday, finalized.ToDate);

        events.SetEvents([original, endOfSunday, late]);
        clock.Advance(TimeSpan.FromMinutes(5));
        await WaitUntilAsync(() => queue.Jobs.Count(job => job.Status == ReportJobStatus.Completed) == 2);
        var updated = WeeklyReportUseCase.ToRangeReport(repository.Reports[2]);
        Assert.NotNull(updated);
        Assert.False(Assert.IsType<ReportEvidenceStamp>(updated.Evidence).IsPreview);
        Assert.Equal(3, updated.TotalEvents);
        Assert.All(queue.Jobs, job =>
        {
            Assert.Equal(weekStart, job.TargetDate);
            Assert.Equal(ReportTriggerSource.ScheduledWeekly, job.TriggerSource);
            Assert.False(job.ForceOverwrite);
        });

        var reads = events.ReadsFor(weekStart, sunday);
        clock.Advance(TimeSpan.FromMinutes(5));
        await WaitUntilAsync(() => events.ReadsFor(weekStart, sunday) > reads);
        Assert.Collection(queue.Jobs, AssertCompleted, AssertCompleted);
        Assert.Equal(3, service.Calls);

        static void AssertCompleted(ReportJob job) => Assert.Equal(ReportJobStatus.Completed, job.Status);
    }

    [Theory]
    [InlineData(DayOfWeek.Monday, 30)]
    [InlineData(DayOfWeek.Wednesday, 2)]
    public async Task Worker_WeeklySchedule_TargetsLatestClosedWeek(DayOfWeek scheduledDay, int dayOfMonth)
    {
        var month = dayOfMonth == 30 ? 11 : 12;
        var clock = new FixedClock(new DateTimeOffset(2026, month, dayOfMonth, 9, 0, 0, TimeSpan.Zero));
        var weekStart = new DateOnly(2026, 11, 23);
        var events = new FakeEventRepository(
        [
            Event("previous-week", new DateTimeOffset(2026, 11, 29, 23, 0, 0, TimeSpan.Zero)),
            Event("current-week", new DateTimeOffset(2026, 11, 30, 7, 0, 0, TimeSpan.Zero))
        ]);
        var queue = new FakeReportQueue();
        var repository = new InMemoryWeeklyRepository();
        var weekly = new WeeklyReportUseCase(new RangeReportUseCase(new SnapshotRangeReportService(), clock), repository, clock, events);
        await using var worker = CreateWorker(
            queue,
            new FakeRunner(),
            new InMemoryReportRepository(),
            events,
            clock,
            options: new ReportScheduleOptions { EnableStartupCatchUp = false, PollInterval = TimeSpan.FromMilliseconds(10) },
            settings: new ReportScheduleSettings(new TimeOnly(0, 30), false, true, scheduledDay, new TimeOnly(8, 0)),
            weekly: weekly);

        await worker.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => queue.Jobs.Any(job => job.Status == ReportJobStatus.Completed));

        Assert.Equal(weekStart, Assert.Single(queue.Jobs).TargetDate);
        Assert.Equal(1, WeeklyReportUseCase.ToRangeReport(Assert.Single(repository.Reports))?.TotalEvents);
    }

    [Fact]
    public async Task WeeklyReport_FinalizesPreview_WhenWeekClosesWithUnchangedEvidence()
    {
        var sunday = new DateTimeOffset(2026, 11, 29, 23, 59, 0, TimeSpan.Zero);
        var clock = new FixedClock(sunday);
        var date = DateOnly.FromDateTime(sunday.DateTime);
        var events = new FakeEventRepository([Event("original", sunday)]);
        var service = new SnapshotRangeReportService();
        var weekly = new WeeklyReportUseCase(new RangeReportUseCase(service, clock), new InMemoryWeeklyRepository(), clock, events);

        var preview = await weekly.GenerateAsync(date, forceOverwrite: false, ReportTriggerSource.Manual);
        clock.Advance(TimeSpan.FromMinutes(1));
        var finalized = await weekly.GenerateAsync(date, forceOverwrite: false, ReportTriggerSource.Manual);

        var previewEvidence = Assert.IsType<ReportEvidenceStamp>(WeeklyReportUseCase.ToRangeReport(preview)?.Evidence);
        var finalEvidence = Assert.IsType<ReportEvidenceStamp>(WeeklyReportUseCase.ToRangeReport(finalized)?.Evidence);
        Assert.True(previewEvidence.IsPreview);
        Assert.False(finalEvidence.IsPreview);
        Assert.Equal(previewEvidence.Fingerprint, finalEvidence.Fingerprint);
        Assert.Equal(2, finalized.Version);
        Assert.Equal(2, service.Calls);
    }

    [Fact]
    public async Task WeeklyReport_ReplacesEmptyVersionWhenEvidenceArrives_AndReplacesRemovedEvidence()
    {
        var weekStart = new DateOnly(2026, 11, 23);
        var clock = new FixedClock(new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.Zero));
        var events = new FakeEventRepository([]);
        var repository = new InMemoryWeeklyRepository();
        var service = new SnapshotRangeReportService();
        var weekly = new WeeklyReportUseCase(new RangeReportUseCase(service, clock), repository, clock, events);

        var empty = await weekly.GenerateAsync(weekStart, forceOverwrite: false, ReportTriggerSource.Manual);
        events.SetEvents([Event("late", new DateTimeOffset(2026, 11, 29, 23, 0, 0, TimeSpan.Zero))]);
        var updated = await weekly.GenerateAsync(weekStart, forceOverwrite: false, ReportTriggerSource.Manual);
        var unchanged = await weekly.GenerateWithOutcomeAsync(weekStart, forceOverwrite: false, ReportTriggerSource.Manual);
        events.SetEvents([]);
        var removed = await weekly.GenerateAsync(weekStart, forceOverwrite: false, ReportTriggerSource.Manual);

        Assert.Equal(1, empty.Version);
        Assert.Equal(2, updated.Version);
        Assert.Equal(1, WeeklyReportUseCase.ToRangeReport(updated)?.TotalEvents);
        Assert.Equal(updated.Id, unchanged.Report.Id);
        Assert.False(unchanged.Created);
        Assert.Equal(3, removed.Version);
        Assert.Equal(0, WeeklyReportUseCase.ToRangeReport(removed)?.TotalEvents);
        Assert.Equal(3, service.Calls);
        Assert.Equal(4, events.SnapshotReads);
    }

    [Fact]
    public async Task WeeklyReport_ConcurrentRequestsForSameEvidenceStoreOnlyOneVersion()
    {
        var weekStart = new DateOnly(2026, 11, 23);
        var clock = new FixedClock(new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.Zero));
        var events = new FakeEventRepository([Event("record", new DateTimeOffset(2026, 11, 29, 23, 0, 0, TimeSpan.Zero))]);
        var repository = new InMemoryWeeklyRepository();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new SnapshotRangeReportService { BlockFirstUntil = release.Task };
        var weekly = new WeeklyReportUseCase(new RangeReportUseCase(service, clock), repository, clock, events);

        var manual = weekly.GenerateWithOutcomeAsync(weekStart, false, ReportTriggerSource.Manual);
        var scheduled = weekly.GenerateWithOutcomeAsync(weekStart, false, ReportTriggerSource.ScheduledWeekly);
        release.SetResult();
        var outputs = await Task.WhenAll(manual, scheduled);

        Assert.Single(outputs, item => item.Created);
        Assert.Equal(outputs[0].Report.Id, outputs[1].Report.Id);
        Assert.Single(repository.Reports);
        Assert.Equal(1, service.Calls);
    }

    private sealed class SnapshotRangeReportService : IRangeReportService
    {
        public int Calls { get; private set; }
        public Task? BlockFirstUntil { get; init; }

        public Task<RangeReport> GenerateAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct) =>
            throw new InvalidOperationException("周报生成应使用已经读取的证据快照。");

        public async Task<RangeReport> GenerateAsync(
            DateOnly fromDate,
            DateOnly toDate,
            ReportEvidenceSnapshot snapshot,
            ReportEvidenceStamp evidence,
            CancellationToken ct)
        {
            Calls++;
            if (Calls == 1 && BlockFirstUntil is { } gate)
            {
                await gate.WaitAsync(ct);
            }

            var stats = snapshot.Events.GroupBy(item => item.Timestamp.LocalDate)
                .Select(group => new DailyActivityStat(group.Key, group.Count(), 0, new Dictionary<string, int>()))
                .ToArray();
            return new RangeReport(fromDate, toDate, "# 周报", "{}", stats, "test", false, null) { Evidence = evidence };
        }
    }

    private sealed class InMemoryWeeklyRepository : IWeeklyReportRepository
    {
        public List<WeeklyReport> Reports { get; } = [];

        public Task<WeeklyReport?> GetLatestAsync(DateOnly weekStart, CancellationToken ct) =>
            Task.FromResult(Reports
                .Where(report => report.WeekStart == weekStart)
                .OrderByDescending(report => report.Version)
                .FirstOrDefault());

        public Task<IReadOnlyList<WeeklyReport>> ListVersionsAsync(DateOnly weekStart, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WeeklyReport>>(Reports
                .Where(report => report.WeekStart == weekStart)
                .OrderByDescending(report => report.Version)
                .ToList());

        public Task<WeeklyReport> AppendAsync(
            DateOnly weekStart,
            DateOnly weekEnd,
            string markdown,
            string payloadJson,
            string modelId,
            ReportTriggerSource triggerSource,
            DateTimeOffset generatedAtUtc,
            CancellationToken ct)
        {
            var version = Reports.Count(report => report.WeekStart == weekStart) + 1;
            var report = new WeeklyReport(
                $"weekly-{version}", weekStart, weekEnd, version, markdown, payloadJson, modelId, triggerSource, generatedAtUtc);
            Reports.Add(report);
            return Task.FromResult(report);
        }
    }

    private static ReportJobWorker CreateWorker(
        FakeReportQueue queue,
        FakeRunner runner,
        InMemoryReportRepository reports,
        FakeEventRepository events,
        FixedClock clock,
        ReportScheduleOptions? options = null,
        ReportScheduleSettings? settings = null,
        WeeklyReportUseCase? weekly = null) =>
        new(
            queue,
            runner,
            reports,
            events,
            clock,
            new FakeScheduleSettings(settings ?? ReportScheduleSettings.Default),
            options ?? new ReportScheduleOptions { PollInterval = TimeSpan.FromMilliseconds(10) },
            NullLogger<ReportJobWorker>.Instance,
            weekly);

    private static ActivityEvent Event(string id, DateTimeOffset occurredAtUtc) =>
        new(
            id,
            OccurredTimestamp.FromInstant(occurredAtUtc, TimeZoneInfo.Utc),
            SourceKind.WindowActivity,
            "Rider",
            "Main.cs");

    private static DailyReport Report(DateOnly date, DateTimeOffset generatedAtUtc, params ActivityEvent[] events) =>
        new(
            $"rpt_{date:yyyyMMdd}",
            date,
            1,
            "# report",
            JsonSerializer.Serialize(new
            {
                Evidence = new ReportEvidenceStamp(ReportEvidenceSnapshot.Create(events, CancellationToken.None).Fingerprint, IsPreview: false)
            }),
            "fake",
            ModelEndpointTier.LocalOffline,
            false,
            ReportTriggerSource.Manual,
            generatedAtUtc);

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 4000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }

    private sealed class FixedClock(DateTimeOffset utcNow) : IClock
    {
        private long _utcTicks = utcNow.UtcTicks;

        public DateTimeOffset UtcNow => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);

        public TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public void Advance(TimeSpan duration) => Interlocked.Add(ref _utcTicks, duration.Ticks);
    }

    private sealed class FakeReportQueue : IReportJobQueue
    {
        private readonly Lock _sync = new();
        private readonly List<ReportJob> _jobs = [];
        private int _claimCalls;

        public int ClaimCalls => Volatile.Read(ref _claimCalls);
        public Action<DateOnly>? BeforeEnqueue { get; init; }

        public IReadOnlyList<ReportJob> Jobs
        {
            get
            {
                lock (_sync)
                {
                    return _jobs.ToArray();
                }
            }
        }

        public Task<EnqueueResult> EnqueueAsync(ReportJobRequest request, CancellationToken ct)
        {
            BeforeEnqueue?.Invoke(request.TargetDate);
            lock (_sync)
            {
                var existing = !request.ForceOverwrite
                    ? _jobs.FirstOrDefault(job => job.TargetDate == request.TargetDate &&
                                                  job.Kind == request.Kind &&
                                                  job.Status is ReportJobStatus.Pending or ReportJobStatus.Running)
                    : null;
                if (existing is not null)
                {
                    return Task.FromResult(new EnqueueResult(existing.Id, true));
                }

                var job = new ReportJob(
                    $"job_{_jobs.Count + 1}",
                    request.TargetDate,
                    request.TriggerSource,
                    request.ForceOverwrite,
                    DateTimeOffset.UtcNow,
                    kind: request.Kind);
                _jobs.Add(job);
                return Task.FromResult(new EnqueueResult(job.Id, false));
            }
        }

        public Task<int> RecoverInterruptedJobsAsync(CancellationToken ct) => Task.FromResult(0);

        public Task<ReportJob?> ClaimNextPendingAsync(CancellationToken ct)
        {
            lock (_sync)
            {
                Interlocked.Increment(ref _claimCalls);
                var job = _jobs.FirstOrDefault(item => item.Status == ReportJobStatus.Pending);
                job?.MarkRunning(DateTimeOffset.UtcNow);
                return Task.FromResult(job);
            }
        }

        public Task UpdateAsync(ReportJob job, CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<ReportJob>> ListRecentJobsAsync(int limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReportJob>>(Jobs.TakeLast(limit).ToArray());
    }

    private sealed class FakeScheduleSettings(ReportScheduleSettings settings) : IReportScheduleSettingsStore
    {
        public ReportScheduleSettings Settings { get; private set; } = settings;

        public ReportScheduleSettings Load() => Settings;

        public Task SaveAsync(ReportScheduleSettings settings, CancellationToken ct)
        {
            Settings = settings;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeEventRepository(IReadOnlyList<ActivityEvent> events) : IEventRepository
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<(DateOnly From, DateOnly To), int> _reads = new();
        private IReadOnlyList<ActivityEvent> _events = events;

        public int SnapshotReads => _reads.Values.Sum();
        public Action<DateOnly, DateOnly>? BeforeSnapshot { get; set; }
        public Func<DateOnly, CancellationToken, Task>? WaitBeforeSnapshot { get; set; }

        /// <summary>Null models a store without a cheap change probe; set it to exercise coalescing.</summary>
        public EventChangeToken? ChangeToken { get; set; }

        public Task<EventChangeToken?> ReadChangeTokenAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct) =>
            Task.FromResult(ChangeToken);

        public int ReadsFor(DateOnly fromDate, DateOnly toDate) => _reads.GetValueOrDefault((fromDate, toDate));

        public void SetEvents(IReadOnlyList<ActivityEvent> items) => Volatile.Write(ref _events, items);

        public async Task<ReportEvidenceSnapshot> ReadReportSnapshotAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct)
        {
            BeforeSnapshot?.Invoke(fromDate, toDate);
            if (WaitBeforeSnapshot is { } wait)
            {
                await wait(fromDate, ct);
            }

            var snapshot = ReportEvidenceSnapshot.Create(Volatile.Read(ref _events).Where(
                item => item.Timestamp.LocalDate >= fromDate && item.Timestamp.LocalDate <= toDate), ct);
            _reads.AddOrUpdate((fromDate, toDate), 1, static (_, reads) => reads + 1);
            return snapshot;
        }

        public Task AppendBatchAsync(IReadOnlyList<ActivityEvent> items, CancellationToken ct) => Task.CompletedTask;

        public Task AppendWithMediaBatchAsync(IReadOnlyList<EventWithMediaWrite> items, CancellationToken ct) =>
            Task.CompletedTask;

        public async IAsyncEnumerable<ActivityEvent> QueryAsync(
            EventQuery query,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            var matches = Volatile.Read(ref _events).Where(item => query.LocalDate is null || item.Timestamp.LocalDate == query.LocalDate);
            if (query.FromLocalDate is { } fromLocalDate)
            {
                matches = matches.Where(item => item.Timestamp.LocalDate >= fromLocalDate);
            }

            if (query.ToLocalDate is { } toLocalDate)
            {
                matches = matches.Where(item => item.Timestamp.LocalDate <= toLocalDate);
            }

            if (query.FromUtc is { } fromUtc)
            {
                matches = matches.Where(item => item.Timestamp.OccurredAtUtc >= fromUtc);
            }

            foreach (var item in matches.Take(query.Limit))
            {
                yield return item;
            }
        }

        public Task<ActivityEvent?> GetByIdAsync(string eventId, CancellationToken ct) =>
            Task.FromResult(Volatile.Read(ref _events).FirstOrDefault(item => item.Id == eventId));

        public Task<IReadOnlyList<DateOnly>> ListActiveDatesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DateOnly>>(Volatile.Read(ref _events).Select(item => item.Timestamp.LocalDate).Distinct().ToArray());

        public Task<bool> DeleteEventAsync(string eventId, CancellationToken ct) => Task.FromResult(false);

        public Task<int> PurgeDateAsync(DateOnly localDate, CancellationToken ct) => Task.FromResult(0);
    }

    private sealed class FakeRunner : IReportGenerationRunner
    {
        private int _calls;
        public int Calls => _calls;

        /// <summary>Simulates a model/store failure that escapes GenerateAsync instead of being reported.</summary>
        public bool ThrowOnGenerate { get; init; }

        public Task<ReportGenerationOutcome> GenerateAsync(ReportJobRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            if (ThrowOnGenerate)
            {
                throw new InvalidOperationException("synthetic generation failure");
            }

            var report = new DailyReport(
                "rpt_1",
                request.TargetDate,
                1,
                "# report",
                "{}",
                "fake",
                ModelEndpointTier.LocalOffline,
                false,
                request.TriggerSource,
                DateTimeOffset.UtcNow);
            return Task.FromResult(new ReportGenerationOutcome(report, false, null));
        }
    }

    private sealed class InMemoryReportRepository(IEnumerable<DailyReport>? initial = null) : IReportRepository
    {
        private readonly List<DailyReport> _reports = initial?.ToList() ?? [];

        public Task<DailyReport?> GetLatestAsync(DateOnly localDate, CancellationToken ct) =>
            Task.FromResult(_reports.Where(report => report.LocalDate == localDate)
                .OrderByDescending(report => report.Version)
                .FirstOrDefault());

        public Task<IReadOnlyList<DailyReport>> ListVersionsAsync(DateOnly localDate, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DailyReport>>(_reports.Where(report => report.LocalDate == localDate)
                .OrderByDescending(report => report.Version)
                .ToArray());

        public Task<DailyReport> AppendAsync(
            DateOnly localDate,
            string markdown,
            string statsJson,
            string modelId,
            ModelEndpointTier endpointTier,
            bool redactionApplied,
            ReportTriggerSource triggerSource,
            DateTimeOffset generatedAtUtc,
            CancellationToken ct)
        {
            var version = _reports.Where(report => report.LocalDate == localDate)
                .Select(report => report.Version)
                .DefaultIfEmpty(0)
                .Max() + 1;
            var report = new DailyReport(
                $"rpt_{version}",
                localDate,
                version,
                markdown,
                statsJson,
                modelId,
                endpointTier,
                redactionApplied,
                triggerSource,
                generatedAtUtc);
            _reports.Add(report);
            return Task.FromResult(report);
        }
    }
}
