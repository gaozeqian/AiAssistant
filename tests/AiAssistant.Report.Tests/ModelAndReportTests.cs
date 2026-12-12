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
        Assert.Equal(2, model.ReduceCalls);  // invalid first attempt + valid retry
        Assert.Equal(1, model.SegmentCalls); // one semantic timeline entry per work segment
        // Segment summaries keep the model's one-line description plus the concrete evidence, and the
        // model's own timeline entry survives alongside them.
        Assert.Contains("完成模型网关与日报面板开发（Rider · Main.cs）", first.Report.Markdown, StringComparison.Ordinal);
        Assert.Contains("`09:00` 开发", first.Report.Markdown, StringComparison.Ordinal);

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
    public async Task Generator_AllInvalidModelOutputs_DegradesToDeterministicSummary()
    {
        var events = new InMemoryEventRepository([Event("e1", BaseUtc, "Rider", "Main.cs", "工作")]);
        var model = new ScriptedModelGateway { AlwaysInvalidReduce = true };
        var reports = new InMemoryReportRepository();
        var runner = CreateRunner(events, model, reports);

        var outcome = await runner.GenerateAsync(new ReportJobRequest(Date, ReportTriggerSource.Manual), CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.NotNull(outcome.Report);
        Assert.Equal("extractive", outcome.Report!.ModelId);
        Assert.Contains("本日共记录", outcome.Report.Markdown, StringComparison.Ordinal);
        Assert.Single(await reports.ListVersionsAsync(Date, CancellationToken.None));
    }

    [Fact]
    public async Task Generator_DeterministicTimeline_CarriesWindowTitleAndDuration()
    {
        // Regression: the timeline degraded to "09:00 AppA、AppB" even though the slot samples still
        // carried the window titles, so the report could not answer "what did I actually do".
        var events = new InMemoryEventRepository(
        [
            Event("e1", BaseUtc, "Rider", "ReportGenerationRunner.cs", "实现日报合并", endedAt: BaseUtc.AddMinutes(20))
        ]);
        var runner = CreateRunner(events, new ScriptedModelGateway { Operational = false }, new InMemoryReportRepository());

        var outcome = await runner.GenerateAsync(new ReportJobRequest(Date, ReportTriggerSource.Manual), CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.Contains("## 时间线", outcome.Report!.Markdown, StringComparison.Ordinal);
        Assert.Contains("Rider · ReportGenerationRunner.cs（20 分钟）", outcome.Report.Markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Generator_ModelTimeline_IsMergedWithSlotEvidence_InsteadOfReplaced()
    {
        var events = new InMemoryEventRepository([Event("e1", BaseUtc.AddHours(8), "Rider", "Main.cs")]);
        var model = new ScriptedModelGateway();
        var runner = CreateRunner(events, model, new InMemoryReportRepository());

        var outcome = await runner.GenerateAsync(new ReportJobRequest(Date, ReportTriggerSource.Manual), CancellationToken.None);

        Assert.True(outcome.Succeeded);
        // The model's semantic label survives and is enriched with the slot's title and duration.
        Assert.Contains("`09:00` 开发（Rider · Main.cs，1 分钟）", outcome.Report!.Markdown, StringComparison.Ordinal);
        // A 30-second single-event block stays with the deterministic row instead of eating the hour.
        Assert.Equal(0, model.SegmentCalls);
    }

    [Fact]
    public void ReportJsonSchema_AllowsMissingOrNullTimeline()
    {
        // Timeline is optional: the runner fills every uncovered slot deterministically. Requiring it
        // burned two retries and pushed small local models into the degraded report.
        const string withoutTimeline = """
            {"overview":"完成日报闭环","highlights":["接入模型"],"projects":[],"standup":{"yesterday":"S4","today":"","blockers":[]}}
            """;
        Assert.True(ReportJsonSchema.TryParse(withoutTimeline, out var document, out var error));
        Assert.Equal(string.Empty, error);
        Assert.Empty(document!.Timeline);

        const string nullCollections = """
            {"overview":"完成日报闭环","highlights":["接入模型"],"projects":null,"timeline":null,"standup":null}
            """;
        Assert.True(ReportJsonSchema.TryParse(nullCollections, out var nullDocument, out _));
        Assert.Empty(nullDocument!.Timeline);
        Assert.Empty(nullDocument.Projects);
        Assert.Empty(nullDocument.Actions);
        Assert.Empty(nullDocument.Standup.Blockers);

        const string withActions = """
            {"overview":"完成日报闭环","highlights":["接入模型"],"actions":["补充测试 [E1]",""],"timeline":[],"standup":{"yesterday":"","today":"","blockers":[]}}
            """;
        Assert.True(ReportJsonSchema.TryParse(withActions, out var actionDocument, out _));
        Assert.Equal(new[] { "补充测试 [E1]" }, actionDocument!.Actions);
    }

    [Fact]
    public async Task Generator_BindsCitationsToEventIds_AndKeepsUncitedClaimsExplicit()
    {
        var events = new InMemoryEventRepository(
        [
            Event("e1", BaseUtc, "Rider", "Main.cs", "实现模型网关"),
            Event("e2", BaseUtc.AddMinutes(5), "Rider", "Tests.cs", "编写测试")
        ]);
        var model = new ScriptedModelGateway
        {
            CustomReduce = """
                {"overview":"完成日报闭环 [E1]","highlights":["接入模型网关 [E1]","未引用的结论 [E99]"],"projects":[],"timeline":[],"standup":{"yesterday":"","today":"","blockers":[]}}
                """
        };
        var runner = CreateRunner(events, model, new InMemoryReportRepository());

        var outcome = await runner.GenerateAsync(new ReportJobRequest(Date, ReportTriggerSource.Manual), CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.Contains("[E1]", outcome.Report!.Markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("[E99]", outcome.Report.Markdown, StringComparison.Ordinal);
        Assert.Contains("## 证据", outcome.Report.Markdown, StringComparison.Ordinal);

        using var stats = JsonDocument.Parse(outcome.Report.StatsJson);
        var root = stats.RootElement;
        Assert.Contains("\"EventId\":\"e1\"", outcome.Report.StatsJson, StringComparison.Ordinal);
        var highlights = root.GetProperty("Citations").EnumerateArray()
            .Where(claim => claim.GetProperty("Section").GetString() == "highlights")
            .ToArray();
        Assert.Equal(2, highlights.Length);
        Assert.Equal("接入模型网关", highlights[0].GetProperty("Claim").GetString());
        Assert.Equal(1, highlights[0].GetProperty("EvidenceNumbers")[0].GetInt32());
        Assert.Equal(0, highlights[1].GetProperty("EvidenceNumbers").GetArrayLength());
    }

    [Fact]
    public async Task Generator_KeepsOnlyCitedActions_AndRendersTheNextStepsSection()
    {
        var events = new InMemoryEventRepository([Event("e1", BaseUtc, "Rider", "Main.cs", "实现模型网关")]);
        var model = new ScriptedModelGateway
        {
            CustomReduce = """
                {"overview":"完成日报闭环 [E1]","highlights":["接入模型网关 [E1]"],"projects":[],"actions":["补充回归测试 [E1]","未引用证据的待办"],"timeline":[],"standup":{"yesterday":"","today":"","blockers":[]}}
                """
        };
        var runner = CreateRunner(events, model, new InMemoryReportRepository());

        var outcome = await runner.GenerateAsync(new ReportJobRequest(Date, ReportTriggerSource.Manual), CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.Contains("## 下一步", outcome.Report!.Markdown, StringComparison.Ordinal);
        Assert.Contains("补充回归测试 [E1]", outcome.Report.Markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("未引用证据的待办", outcome.Report.Markdown, StringComparison.Ordinal);

        using var stats = JsonDocument.Parse(outcome.Report.StatsJson);
        var actions = stats.RootElement.GetProperty("Citations").EnumerateArray()
            .Where(claim => claim.GetProperty("Section").GetString() == "actions")
            .ToArray();
        Assert.Single(actions);
        Assert.Equal("补充回归测试", actions[0].GetProperty("Claim").GetString());
        Assert.Equal(1, actions[0].GetProperty("EvidenceNumbers")[0].GetInt32());
    }

    [Fact]
    public async Task Generator_ProjectRules_RenderDeterministicProjectTable()
    {
        var events = new InMemoryEventRepository(
        [
            Event("e1", BaseUtc, "Rider", "AiAssistant Reports", "实现项目归因", endedAt: BaseUtc.AddMinutes(30))
        ]);
        var projects = new InMemoryProjectRepository(
            [new ProjectDefinition("prj", "AiAssistant", null, false)],
            [new ProjectRule("rule", "prj", ProjectRuleField.WindowTitle, ProjectRuleMatch.Contains, "AiAssistant", 10, true)]);
        var runner = new ReportGenerationRunner(
            events,
            new ScriptedModelGateway { Operational = false },
            new InMemoryReportRepository(),
            new SystemClock(),
            new SensitiveDataRedactor(),
            new ReportGenerationOptions { MaxStructuredRetries = 1 },
            NullLogger<ReportGenerationRunner>.Instance,
            projects);

        var outcome = await runner.GenerateAsync(
            new ReportJobRequest(Date, ReportTriggerSource.Manual),
            CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.Contains("## 项目进展", outcome.Report!.Markdown, StringComparison.Ordinal);
        Assert.Contains("| AiAssistant |", outcome.Report.Markdown, StringComparison.Ordinal);
        Assert.Contains("30 分钟", outcome.Report.Markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void FocusScore_UsesDeepWorkAndContextSwitches_AndIsUnavailableForTinySamples()
    {
        var aggregator = new ActivityDigestAggregator();
        aggregator.Add(Event("f1", BaseUtc, "Rider", "Main.cs", endedAt: BaseUtc.AddMinutes(35)));
        aggregator.Add(Event("f2", BaseUtc.AddMinutes(40), "Slack", "Chat", endedAt: BaseUtc.AddMinutes(42)));
        aggregator.Add(Event("f3", BaseUtc.AddMinutes(43), "Rider", "Tests.cs", endedAt: BaseUtc.AddMinutes(70)));
        var digest = aggregator.Build();

        var score = FocusScoreCalculator.Compute(digest, new AppCategoryCatalog());

        Assert.InRange(score.Score, 0, 100);
        Assert.NotEqual("样本不足", score.Level);
        Assert.Contains("深度工作块", score.Summary, StringComparison.Ordinal);

        var tiny = new ActivityDigestAggregator();
        tiny.Add(Event("t1", BaseUtc, "Rider", "Main.cs", endedAt: BaseUtc.AddMinutes(5)));
        Assert.Equal("样本不足", FocusScoreCalculator.Compute(tiny.Build(), new AppCategoryCatalog()).Level);
    }

    [Fact]
    public async Task RangeReport_ProjectRules_RenderProjectProgressSection()
    {
        var events = new InMemoryEventRepository(
        [
            Event("e1", BaseUtc, "Rider", "AiAssistant Weekly", "完成项目周报", endedAt: BaseUtc.AddMinutes(25))
        ]);
        var projects = new InMemoryProjectRepository(
            [new ProjectDefinition("prj", "AiAssistant", null, false)],
            [new ProjectRule("rule", "prj", ProjectRuleField.WindowTitle, ProjectRuleMatch.Contains, "AiAssistant", 10, true)]);
        var service = new ActivityRangeReportService(
            events,
            new ScriptedModelGateway { Operational = false },
            new SensitiveDataRedactor(),
            NullLogger<ActivityRangeReportService>.Instance,
            ModelEndpointTier.LocalOffline,
            new ReportGenerationOptions(),
            categories: null,
            projects);

        var report = await service.GenerateAsync(Date, Date, CancellationToken.None);

        Assert.Contains("## 项目进展", report.Markdown, StringComparison.Ordinal);
        Assert.Contains("AiAssistant", report.Markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RangeReport_IncludesCalendarPlanSection()
    {
        var events = new InMemoryEventRepository(
            [Event("e1", BaseUtc, "Rider", "Main.cs", "实现日历集成", endedAt: BaseUtc.AddMinutes(25))]);
        var calendar = new FakeCalendarContext(
        [
            new CalendarContextEntry(Date, new TimeOnly(14, 0), new TimeOnly(15, 0), "客户评审", null, AllDay: false)
        ]);
        var service = new ActivityRangeReportService(
            events,
            new ScriptedModelGateway { Operational = false },
            new SensitiveDataRedactor(),
            NullLogger<ActivityRangeReportService>.Instance,
            ModelEndpointTier.LocalOffline,
            new ReportGenerationOptions(),
            categories: null,
            projects: null,
            projectAttributions: null,
            calendar: calendar);

        var report = await service.GenerateAsync(Date, Date, CancellationToken.None);

        Assert.Contains("## 会议与计划", report.Markdown, StringComparison.Ordinal);
        Assert.Contains("14:00-15:00 客户评审", report.Markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AttributionService_UsesModelForUnmatched_AndNeverOverwritesUser()
    {
        var events = new[]
        {
            Event("e1", BaseUtc, "Rider", "维护项目门户")
        };
        var projects = new InMemoryProjectRepository(
            [
                new ProjectDefinition("ai", "AiAssistant", null, false),
                new ProjectDefinition("portal", "门户", null, false)
            ],
            []);
        var store = new InMemoryAttributionRepository();
        var gateway = new ScriptedModelGateway
        {
            CustomAttribution = """
                {"attributions":[{"eventId":"e1","project":"AiAssistant","confidence":0.9}]}
                """
        };
        var service = new ProjectAttributionService(
            projects,
            store,
            gateway,
            NullLogger<ProjectAttributionService>.Instance);

        var first = await service.AttributeAsync(events, CancellationToken.None);

        Assert.True(first.TryGetValue("e1", out var modelAttribution));
        Assert.Equal(ProjectAttributionMethod.Model, modelAttribution!.Method);
        Assert.Equal("ai", modelAttribution.ProjectId);
        Assert.Equal("ai", (await store.GetForEventsAsync(["e1"], CancellationToken.None))["e1"].ProjectId);

        Assert.True(await store.UpsertAsync(
            new ProjectAttribution("e1", "portal", ProjectAttributionMethod.User, null, 1),
            CancellationToken.None));
        var second = await service.AttributeAsync(events, CancellationToken.None);

        Assert.Equal(ProjectAttributionMethod.User, second["e1"].Method);
        Assert.Equal("portal", second["e1"].ProjectId);
    }

    [Fact]
    public async Task DailyReport_IncludesCalendarContextAsPlanBackground()
    {
        var events = new InMemoryEventRepository(
            [Event("e1", BaseUtc, "Rider", "Main.cs", "实现日历集成")]);
        var model = new ScriptedModelGateway();
        var reports = new InMemoryReportRepository();
        var calendar = new FakeCalendarContext(
        [
            new CalendarContextEntry(
                Date,
                new TimeOnly(10, 0),
                new TimeOnly(10, 30),
                "架构评审",
                "会议室 A",
                AllDay: false)
        ]);
        var runner = CreateRunner(events, model, reports, calendar);

        var outcome = await runner.GenerateAsync(
            new ReportJobRequest(Date, ReportTriggerSource.Manual),
            CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.NotNull(outcome.Report);
        Assert.Contains("## 会议与计划", outcome.Report!.Markdown, StringComparison.Ordinal);
        Assert.Contains("10:00-10:30 架构评审", outcome.Report.Markdown, StringComparison.Ordinal);
        Assert.Contains("会议室 A", outcome.Report.Markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProjectSummary_AppliesUserRuleAndStoredModelPrecedence()
    {
        var events = new InMemoryEventRepository(
        [
            Event("e1", BaseUtc, "Rider", "Main.cs"),
            Event("e2", BaseUtc.AddMinutes(5), "Chrome", "Docs"),
            Event("e3", BaseUtc.AddMinutes(10), "Terminal", "build")
        ]);
        var projects = new InMemoryProjectRepository(
            [
                new ProjectDefinition("ai", "AiAssistant", null, false),
                new ProjectDefinition("portal", "门户", null, false),
                new ProjectDefinition("ops", "运维", null, false)
            ],
            [
                new ProjectRule("r1", "ai", ProjectRuleField.AppName, ProjectRuleMatch.Contains, "Rider", 0, true)
            ]);
        var store = new InMemoryAttributionRepository();
        Assert.True(await store.UpsertAsync(
            new ProjectAttribution("e1", "portal", ProjectAttributionMethod.Model, null, 0.9),
            CancellationToken.None));
        Assert.True(await store.UpsertAsync(
            new ProjectAttribution("e2", "portal", ProjectAttributionMethod.User, null, 1),
            CancellationToken.None));
        Assert.True(await store.UpsertAsync(
            new ProjectAttribution("e3", "ops", ProjectAttributionMethod.Model, null, 0.8),
            CancellationToken.None));

        var summary = await new ProjectSummaryService(events, projects, store)
            .GetAsync(Date, Date, null, CancellationToken.None);

        Assert.Equal(3, summary.TotalEvents);
        var ai = Assert.Single(summary.Projects, entry => entry.ProjectName == "AiAssistant");
        Assert.Equal(1, ai.EventCount);
        var portal = Assert.Single(summary.Projects, entry => entry.ProjectName == "门户");
        Assert.Equal(1, portal.EventCount);
        var ops = Assert.Single(summary.Projects, entry => entry.ProjectName == "运维");
        Assert.Equal(1, ops.EventCount);
    }

    private sealed class FakeCalendarContext(IReadOnlyList<CalendarContextEntry> entries)
        : ICalendarContextProvider
    {
        public Task<IReadOnlyList<CalendarContextEntry>> GetAsync(
            DateOnly fromDate,
            DateOnly toDate,
            CancellationToken ct = default) =>
            Task.FromResult(entries);
    }

    private sealed class InMemoryAttributionRepository : IProjectAttributionRepository
    {
        private readonly Dictionary<string, ProjectAttribution> _items = new(StringComparer.Ordinal);

        public Task<IReadOnlyDictionary<string, ProjectAttribution>> GetForEventsAsync(
            IReadOnlyCollection<string> eventIds,
            CancellationToken ct)
        {
            IReadOnlyDictionary<string, ProjectAttribution> result = eventIds
                .Where(_items.ContainsKey)
                .ToDictionary(id => id, id => _items[id], StringComparer.Ordinal);
            return Task.FromResult(result);
        }

        public Task<bool> UpsertAsync(ProjectAttribution attribution, CancellationToken ct)
        {
            if (_items.TryGetValue(attribution.EventId, out var existing))
            {
                if (existing.Method == ProjectAttributionMethod.User &&
                    attribution.Method != ProjectAttributionMethod.User)
                {
                    return Task.FromResult(false);
                }

                if (existing.Method == ProjectAttributionMethod.Rule &&
                    attribution.Method == ProjectAttributionMethod.Model)
                {
                    return Task.FromResult(false);
                }
            }

            _items[attribution.EventId] = attribution;
            return Task.FromResult(true);
        }

        public Task<bool> DeleteAsync(string eventId, CancellationToken ct) =>
            Task.FromResult(_items.Remove(eventId));
    }

    private sealed class InMemoryProjectRepository(
        IReadOnlyList<ProjectDefinition> projects,
        IReadOnlyList<ProjectRule> rules) : IProjectRepository
    {
        public Task<IReadOnlyList<ProjectDefinition>> ListProjectsAsync(CancellationToken ct) =>
            Task.FromResult(projects);

        public Task<IReadOnlyList<ProjectRule>> ListRulesAsync(CancellationToken ct) =>
            Task.FromResult(rules);

        public Task<string> CreateProjectAsync(string name, string? description, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<bool> UpdateProjectAsync(
            string projectId,
            string name,
            string? description,
            bool archived,
            CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> DeleteProjectAsync(string projectId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<string> CreateRuleAsync(
            string projectId,
            ProjectRuleField field,
            ProjectRuleMatch match,
            string pattern,
            int priority,
            CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> UpdateRuleAsync(
            string ruleId,
            ProjectRuleField field,
            ProjectRuleMatch match,
            string pattern,
            int priority,
            bool enabled,
            CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> DeleteRuleAsync(string ruleId, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private static ReportGenerationRunner CreateRunner(
        IEventRepository events,
        IModelGateway model,
        IReportRepository reports,
        ICalendarContextProvider? calendar = null) =>
        new(
            events,
            model,
            reports,
            new SystemClock(),
            new SensitiveDataRedactor(),
            new ReportGenerationOptions { MaxStructuredRetries = 1 },
            NullLogger<ReportGenerationRunner>.Instance,
            calendar: calendar);

    private static ActivityEvent Event(
        string id,
        DateTimeOffset at,
        string app,
        string title,
        string? text = null,
        DateTimeOffset? endedAt = null) =>
        new(
            id,
            OccurredTimestamp.FromInstant(at, TimeZoneInfo.Utc),
            SourceKind.WindowActivity,
            app,
            title,
            extractedText: text,
            endedAtUtc: endedAt);

    private sealed class ScriptedModelGateway : IModelGateway
    {
        public int SegmentCalls { get; private set; }
        public int ReduceCalls { get; private set; }
        public bool AlwaysInvalidReduce { get; init; }
        public string? CustomReduce { get; init; }
        public string? CustomAttribution { get; init; }
        public bool Operational { get; init; } = true;
        public CapabilityState Capability => Operational
            ? CapabilityState.Supported(CapabilityKind.AccessibilityText, "fake model")
            : CapabilityState.Unavailable(CapabilityKind.ModelGateway, "offline");
        public string ChatModelId => "gemma4:12b";
        public string EmbeddingModelId => "embeddinggemma-2:740m";

        public Task<ModelCompletionResult> CompleteAsync(ModelCompletionRequest request, CancellationToken ct)
        {
            if (request.Purpose == "report-segment")
            {
                SegmentCalls++;
                return Task.FromResult(Result("完成模型网关与日报面板开发。"));
            }

            if (request.Purpose == "project-attribution")
            {
                return Task.FromResult(Result(CustomAttribution ?? """{"attributions":[]}"""));
            }

            ReduceCalls++;
            var invalid = AlwaysInvalidReduce || ReduceCalls == 1;
            var text = invalid
                ? "这不是 JSON"
                : CustomReduce ?? """
                  {"overview":"完成日报闭环 [E1]","highlights":["接入模型网关 [E1]","完成版本化日报 [E2]"],"projects":[{"name":"AiAssistant","summary":"S5 [E1]","durationMinutes":120}],"actions":["跟进测试 [E1]"],"timeline":[{"time":"09:00","activity":"开发"}],"standup":{"yesterday":"S4","today":"S5 联调","blockers":[]}}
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
    public async Task Worker_ReportsRunnerStagesAndCompletion()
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
            new FixedClock(LocalMorning));
        var progress = new List<ReportProgress>();
        worker.ProgressChanged += (_, update) =>
        {
            lock (progress)
            {
                progress.Add(update);
            }
        };

        await worker.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => queue.Jobs.Count > 0 && runner.Calls > 0 &&
            queue.Jobs.All(job => job.Status == ReportJobStatus.Completed));
        await worker.DisposeAsync();

        ReportProgress[] observed;
        lock (progress)
        {
            observed = progress.ToArray();
        }

        Assert.Contains(observed, update =>
            update.Stage == ReportProgressStage.Persisting && update.Percent == 90);
        var completed = Assert.Single(
            observed,
            update => update.Stage == ReportProgressStage.Completed);
        Assert.Equal(100, completed.Percent);
        Assert.Equal(ReportTriggerSource.StartupCatchUp, completed.TriggerSource);
        Assert.Equal(TargetDate, completed.TargetDate);
        Assert.All(observed, update => Assert.Equal(ReportJobKind.Daily, update.Kind));
    }

    [Fact]
    public async Task Worker_Startup_ChecksPreviousDayBeforeConfiguredTime()
    {
        var queue = new FakeReportQueue();
        var runner = new FakeRunner();
        var events = new FakeEventRepository(
            [Event("e1", new DateTimeOffset(2026, 11, 19, 10, 0, 0, TimeSpan.Zero))]);
        // 00:10 is before the 18:30 scheduled time, so only the startup check can enqueue.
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
    public async Task Worker_Startup_Regenerates_WhenActivityArrivedAfterLatestReport()
    {
        var reportTime = new DateTimeOffset(2026, 11, 19, 18, 0, 0, TimeSpan.Zero);
        var queue = new FakeReportQueue();
        var runner = new FakeRunner();
        var reports = new InMemoryReportRepository([Report(TargetDate, reportTime)]);
        var events = new FakeEventRepository(
        [
            Event("e1", reportTime.AddHours(-2)),
            Event("e2", reportTime.AddHours(2))
        ]);
        var worker = CreateWorker(queue, runner, reports, events, new FixedClock(LocalMorning));

        await worker.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => queue.Jobs.Count > 0 && runner.Calls > 0 &&
            queue.Jobs.All(job => job.Status is ReportJobStatus.Completed or ReportJobStatus.SkippedAlreadyExists));
        await worker.DisposeAsync();

        var job = Assert.Single(queue.Jobs);
        Assert.True(job.ForceOverwrite);
        Assert.Equal(ReportTriggerSource.StartupCatchUp, job.TriggerSource);
    }

    [Fact]
    public async Task Worker_Startup_SkipsRegeneration_WhenNoActivityAfterLatestReport()
    {
        var reportTime = new DateTimeOffset(2026, 11, 19, 21, 0, 0, TimeSpan.Zero);
        var queue = new FakeReportQueue();
        var runner = new FakeRunner();
        var reports = new InMemoryReportRepository([Report(TargetDate, reportTime)]);
        var events = new FakeEventRepository([Event("e1", reportTime.AddHours(-1))]);
        var worker = CreateWorker(queue, runner, reports, events, new FixedClock(LocalMorning));

        await worker.StartAsync(CancellationToken.None);
        await Task.Delay(200);
        await worker.DisposeAsync();

        Assert.Empty(queue.Jobs);
        Assert.Equal(0, runner.Calls);
    }

    [Fact]
    public async Task Worker_ScheduledCheck_TargetsTodayAtConfiguredTime()
    {
        var queue = new FakeReportQueue();
        var runner = new FakeRunner();
        var today = new DateOnly(2026, 11, 20);
        var events = new FakeEventRepository(
            [Event("e1", new DateTimeOffset(2026, 11, 20, 10, 0, 0, TimeSpan.Zero))]);
        var clock = new FixedClock(new DateTimeOffset(2026, 11, 20, 18, 30, 0, TimeSpan.Zero));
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
        Assert.Equal(today, job.TargetDate);
        Assert.Equal(ReportTriggerSource.ScheduledDaily, job.TriggerSource);
    }

    [Fact]
    public async Task Worker_StartupAfterConfiguredTime_QueuesYesterdayAndToday()
    {
        var queue = new FakeReportQueue();
        var runner = new FakeRunner();
        var events = new FakeEventRepository(
        [
            Event("e1", new DateTimeOffset(2026, 11, 19, 10, 0, 0, TimeSpan.Zero)),
            Event("e2", new DateTimeOffset(2026, 11, 20, 10, 0, 0, TimeSpan.Zero))
        ]);
        var clock = new FixedClock(new DateTimeOffset(2026, 11, 20, 19, 0, 0, TimeSpan.Zero));
        var worker = CreateWorker(queue, runner, new InMemoryReportRepository(), events, clock);

        await worker.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => queue.Jobs.Count >= 2 && runner.Calls >= 2 &&
            queue.Jobs.All(job => job.Status is ReportJobStatus.Completed or ReportJobStatus.SkippedAlreadyExists));
        await worker.DisposeAsync();

        Assert.Equal(2, queue.Jobs.Count);
        Assert.Contains(queue.Jobs, job => job.TargetDate == new DateOnly(2026, 11, 19));
        Assert.Contains(queue.Jobs, job => job.TargetDate == new DateOnly(2026, 11, 20));
        Assert.All(queue.Jobs, job => Assert.Equal(ReportTriggerSource.StartupCatchUp, job.TriggerSource));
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
        var clock = new FixedClock(new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.Zero));
        var weeklyRepository = new InMemoryWeeklyRepository();
        var weekly = new WeeklyReportUseCase(
            new RangeReportUseCase(new FakeRangeReportService(), clock),
            weeklyRepository,
            clock);
        var events = new FakeEventRepository(
            [Event("e1", new DateTimeOffset(2026, 11, 26, 10, 0, 0, TimeSpan.Zero))]);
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
        await WaitUntilAsync(() => weeklyRepository.Reports.Count > 0);
        await worker.DisposeAsync();

        var job = Assert.Single(queue.Jobs);
        Assert.Equal(ReportJobKind.Weekly, job.Kind);
        Assert.Equal(new DateOnly(2026, 11, 23), job.TargetDate);
        Assert.Equal(ReportTriggerSource.StartupCatchUp, job.TriggerSource);
        Assert.Equal(ReportJobStatus.Completed, job.Status);
    }

    [Fact]
    public async Task Worker_StartupCatchUp_OnFridayEvening_QueuesCurrentWeek()
    {
        var queue = new FakeReportQueue();
        var runner = new FakeRunner();
        var clock = new FixedClock(new DateTimeOffset(2026, 11, 27, 19, 0, 0, TimeSpan.Zero));
        var weeklyRepository = new InMemoryWeeklyRepository();
        var weekly = new WeeklyReportUseCase(
            new RangeReportUseCase(new FakeRangeReportService(), clock),
            weeklyRepository,
            clock);
        var events = new FakeEventRepository(
            [Event("e1", new DateTimeOffset(2026, 11, 25, 10, 0, 0, TimeSpan.Zero))]);
        var worker = CreateWorker(
            queue,
            runner,
            new InMemoryReportRepository(),
            events,
            clock,
            settings: new ReportScheduleSettings(
                new TimeOnly(18, 30),
                Enabled: true,
                WeeklyEnabled: true,
                DayOfWeek.Friday,
                new TimeOnly(18, 30)),
            weekly: weekly);

        await worker.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => weeklyRepository.Reports.Count > 0);
        await worker.DisposeAsync();

        var job = Assert.Single(queue.Jobs);
        Assert.Equal(ReportJobKind.Weekly, job.Kind);
        Assert.Equal(new DateOnly(2026, 11, 23), job.TargetDate);
        Assert.Equal(ReportTriggerSource.StartupCatchUp, job.TriggerSource);
        Assert.Equal(ReportJobStatus.Completed, job.Status);
    }

    [Fact]
    public async Task Worker_ScheduledWeeklyOnFriday_TargetsCurrentWeek()
    {
        var queue = new FakeReportQueue();
        var runner = new FakeRunner();
        var clock = new FixedClock(new DateTimeOffset(2026, 11, 27, 18, 30, 0, TimeSpan.Zero));
        var weeklyRepository = new InMemoryWeeklyRepository();
        var weekly = new WeeklyReportUseCase(
            new RangeReportUseCase(new FakeRangeReportService(), clock),
            weeklyRepository,
            clock);
        var events = new FakeEventRepository(
            [Event("e1", new DateTimeOffset(2026, 11, 25, 10, 0, 0, TimeSpan.Zero))]);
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
            },
            settings: new ReportScheduleSettings(
                new TimeOnly(18, 30),
                Enabled: false,
                WeeklyEnabled: true,
                DayOfWeek.Friday,
                new TimeOnly(18, 30)),
            weekly: weekly);

        await worker.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => weeklyRepository.Reports.Count > 0);
        await worker.DisposeAsync();

        var job = Assert.Single(queue.Jobs);
        Assert.Equal(ReportJobKind.Weekly, job.Kind);
        Assert.Equal(new DateOnly(2026, 11, 23), job.TargetDate);
        Assert.Equal(ReportTriggerSource.ScheduledWeekly, job.TriggerSource);
    }

    [Fact]
    public async Task Worker_StartupCatchUp_SkipsWeekThatAlreadyHasReport()
    {
        var queue = new FakeReportQueue();
        var runner = new FakeRunner();
        var clock = new FixedClock(new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.Zero));
        var weekStart = new DateOnly(2026, 11, 23);
        var weeklyRepository = new InMemoryWeeklyRepository();
        weeklyRepository.Seed(weekStart);
        var weekly = new WeeklyReportUseCase(
            new RangeReportUseCase(new FakeRangeReportService(), clock),
            weeklyRepository,
            clock);
        var events = new FakeEventRepository(
            [Event("e1", new DateTimeOffset(2026, 11, 26, 10, 0, 0, TimeSpan.Zero))]);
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

    private sealed class InMemoryWeeklyRepository : IWeeklyReportRepository
    {
        public List<WeeklyReport> Reports { get; } = [];

        public void Seed(DateOnly weekStart) =>
            Reports.Add(new WeeklyReport(
                $"seed-{weekStart:yyyyMMdd}", weekStart, weekStart.AddDays(6), 1, "# 周报", "{}", "test",
                ReportTriggerSource.ScheduledWeekly, DateTimeOffset.UtcNow));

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

    private static DailyReport Report(DateOnly date, DateTimeOffset generatedAtUtc) =>
        new(
            $"rpt_{date:yyyyMMdd}",
            date,
            1,
            "# report",
            "{}",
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
        public DateTimeOffset UtcNow { get; } = utcNow;

        public TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class FakeReportQueue : IReportJobQueue
    {
        private readonly Lock _sync = new();
        public List<ReportJob> Jobs { get; } = [];

        public Task<EnqueueResult> EnqueueAsync(ReportJobRequest request, CancellationToken ct)
        {
            lock (_sync)
            {
                var existing = !request.ForceOverwrite
                    ? Jobs.FirstOrDefault(job => job.TargetDate == request.TargetDate &&
                                                 job.Kind == request.Kind &&
                                                 job.Status is ReportJobStatus.Pending or ReportJobStatus.Running)
                    : null;
                if (existing is not null)
                {
                    return Task.FromResult(new EnqueueResult(existing.Id, true));
                }

                var job = new ReportJob(
                    $"job_{Jobs.Count + 1}",
                    request.TargetDate,
                    request.TriggerSource,
                    request.ForceOverwrite,
                    DateTimeOffset.UtcNow,
                    kind: request.Kind);
                Jobs.Add(job);
                return Task.FromResult(new EnqueueResult(job.Id, false));
            }
        }

        public Task<int> RecoverInterruptedJobsAsync(CancellationToken ct) => Task.FromResult(0);

        public Task<ReportJob?> ClaimNextPendingAsync(CancellationToken ct)
        {
            lock (_sync)
            {
                var job = Jobs.FirstOrDefault(item => item.Status == ReportJobStatus.Pending);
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
        public Task AppendBatchAsync(IReadOnlyList<ActivityEvent> items, CancellationToken ct) => Task.CompletedTask;

        public Task AppendWithMediaBatchAsync(IReadOnlyList<EventWithMediaWrite> items, CancellationToken ct) =>
            Task.CompletedTask;

        public async IAsyncEnumerable<ActivityEvent> QueryAsync(
            EventQuery query,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            var matches = events.Where(item => query.LocalDate is null || item.Timestamp.LocalDate == query.LocalDate);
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
            Task.FromResult(events.FirstOrDefault(item => item.Id == eventId));

        public Task<IReadOnlyList<DateOnly>> ListActiveDatesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DateOnly>>(events.Select(item => item.Timestamp.LocalDate).Distinct().ToArray());

        public Task<bool> DeleteEventAsync(string eventId, CancellationToken ct) => Task.FromResult(false);

        public Task<int> PurgeDateAsync(DateOnly localDate, CancellationToken ct) => Task.FromResult(0);
    }

    private sealed class FakeRunner : IReportGenerationRunner
    {
        private int _calls;
        public int Calls => _calls;

        public Task<ReportGenerationOutcome> GenerateAsync(
            ReportJobRequest request,
            CancellationToken ct,
            IProgress<ReportGenerationProgress>? progress = null)
        {
            Interlocked.Increment(ref _calls);
            progress?.Report(new ReportGenerationProgress(
                ReportGenerationStage.Persisting,
                90,
                "正在写入日报"));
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
