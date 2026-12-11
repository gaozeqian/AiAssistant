using System.Globalization;
using System.Text;
using System.Text.Json;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using Microsoft.Extensions.Logging;

namespace AiAssistant.Summarization;

public sealed class ReportGenerationOptions
{
    public int MaxStructuredRetries { get; init; } = 2;
    public ModelEndpointTier DefaultTier { get; init; } = ModelEndpointTier.LocalOffline;

    /// <summary>Keyset page size used by <see cref="ReportEventCollector"/> when pulling the full event set.</summary>
    public int EventPageSize { get; init; } = 2000;

    /// <summary>Deterministic timeline bucket size in minutes.</summary>
    public int TimelineSlotMinutes { get; init; } = 60;

    /// <summary>Representative samples kept per timeline slot (longest, earliest and latest event).</summary>
    public int SamplesPerSlot { get; init; } = 3;

    /// <summary>Representative events reserved for the model summary prompt.</summary>
    public int RepresentativeSampleLimit { get; init; } = 60;

    /// <summary>Upper bound on a single event's active-minute span (guards against pathological timestamps).</summary>
    public TimeSpan MaxEventDuration { get; init; } = TimeSpan.FromHours(2);

    /// <summary>Inactivity gap that splits a day into work segments for semantic timeline entries.</summary>
    public TimeSpan InactivityGap { get; init; } = TimeSpan.FromMinutes(12);

    /// <summary>Events per work segment before a new one is forced.</summary>
    public int MaxEventsPerSegment { get; init; } = 80;

    /// <summary>Heaviest work segments summarised per report; 0 keeps the timeline deterministic only.</summary>
    public int MaxSegmentsPerReport { get; init; } = 6;

    /// <summary>Events buffered for segmentation; above this the timeline stays deterministic.</summary>
    public int MaxSegmentationEvents { get; init; } = 20_000;
}

/// <summary>
/// Deterministic aggregation, segment-level summaries, structured reduce, schema validation and
/// versioned persistence. Statistics are computed over the complete event set (no LIMIT or segment
/// truncation); the model only writes the prose summary and the semantic timeline labels from the
/// aggregate, so its call count stays bounded (6-8 small calls) regardless of how many events were
/// captured. When the model is unavailable or keeps failing schema validation, the report degrades
/// to a deterministic summary that still carries per-slot application, window title and duration.
/// </summary>
public sealed class ReportGenerationRunner : IReportGenerationRunner
{
    private static readonly JsonSerializerOptions StatsJsonOptions = new() { WriteIndented = false };
    private readonly IModelGateway _model;
    private readonly IReportRepository _reports;
    private readonly IProjectRepository? _projects;
    private readonly ProjectAttributionService? _projectAttributions;
    private readonly ICalendarContextProvider? _calendar;
    private readonly IClock _clock;
    private readonly ITextRedactor _redactor;
    private readonly ReportGenerationOptions _options;
    private readonly ILogger<ReportGenerationRunner> _logger;
    private readonly ReportEventCollector _collector;
    private readonly ActivitySegmenter _segmenter;

    public ReportGenerationRunner(
        IEventRepository events,
        IModelGateway model,
        IReportRepository reports,
        IClock clock,
        ITextRedactor redactor,
        ReportGenerationOptions options,
        ILogger<ReportGenerationRunner> logger,
        IProjectRepository? projects = null,
        ProjectAttributionService? projectAttributions = null,
        ICalendarContextProvider? calendar = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(reports);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(redactor);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _model = model;
        _reports = reports;
        _projects = projects;
        _projectAttributions = projectAttributions;
        _calendar = calendar;
        _clock = clock;
        _redactor = redactor;
        _options = options;
        _logger = logger;
        _collector = new ReportEventCollector(events, options.EventPageSize);
        _segmenter = new ActivitySegmenter(options.InactivityGap, options.MaxEventsPerSegment);
    }

    public async Task<ReportGenerationOutcome> GenerateAsync(
        ReportJobRequest request,
        CancellationToken ct,
        IProgress<ReportGenerationProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var existing = await _reports.GetLatestAsync(request.TargetDate, ct);
        if (existing is not null && !request.ForceOverwrite)
        {
            return new ReportGenerationOutcome(existing, SkippedExisting: true, FailureReason: null);
        }

        try
        {
            progress?.Report(new ReportGenerationProgress(
                ReportGenerationStage.Collecting,
                5,
                "正在读取活动记录"));
            var (digest, events) = await CollectAsync(new EventQuery(LocalDate: request.TargetDate), ct);

            if (digest.EventCount == 0)
            {
                return new ReportGenerationOutcome(null, false, "该日期没有可生成日报的活动记录。");
            }

            progress?.Report(new ReportGenerationProgress(
                ReportGenerationStage.Collecting,
                25,
                $"已读取 {digest.EventCount} 条活动记录"));
            var stats = BuildStats(request.TargetDate, digest);
            var evidence = ReportEvidenceCatalog.Build(digest);
            var projectDigest = await BuildProjectDigestAsync(events, ct);
            var calendarEntries = await GetCalendarEntriesAsync(request.TargetDate, ct);
            progress?.Report(new ReportGenerationProgress(
                ReportGenerationStage.Summarizing,
                40,
                "正在汇总工作片段"));
            var semanticRows = await SummarizeSegmentsAsync(request.TargetDate, digest, events, ct);
            progress?.Report(new ReportGenerationProgress(
                ReportGenerationStage.Summarizing,
                65,
                "正在生成日报摘要"));
            var promptRows = ReportTimelineBuilder.Compose(
                digest,
                request.TargetDate,
                semanticRows,
                modelTimeline: null,
                _options.TimelineSlotMinutes);
            var (document, reduceResult) = await SummarizeWithRetryAsync(
                request.TargetDate,
                digest,
                promptRows,
                stats,
                evidence,
                projectDigest,
                calendarEntries,
                ct);

            if (document is not null && projectDigest.HasProjects)
            {
                document = document with
                {
                    Projects = FilterOrBuildProjects(document.Projects, projectDigest)
                };
            }

            var degraded = document is null || reduceResult is null;

            // The model timeline is kept and enriched with slot evidence; deterministic rows only fill
            // the hours neither a segment summary nor the model described.
            var timeline = ReportTimelineBuilder.ToItems(ReportTimelineBuilder.Compose(
                digest,
                request.TargetDate,
                semanticRows,
                document?.Timeline,
                _options.TimelineSlotMinutes));

            document = document is null
                ? BuildDeterministicDocument(digest, timeline, semanticRows, stats, projectDigest)
                : new DailyReportDocument
                {
                    Overview = document.Overview,
                    Highlights = document.Highlights,
                    Projects = document.Projects,
                    Actions = document.Actions,
                    Timeline = timeline,
                    Standup = document.Standup
                };

            var binding = ReportClaimBinder.Bind(document, evidence);
            document = binding.Document;
            stats = stats with
            {
                Standup = document.Standup,
                ModelId = degraded ? "extractive" : reduceResult!.ModelId,
                EndpointTier = (degraded ? _options.DefaultTier : reduceResult!.Tier).ToString(),
                RedactionApplied = !degraded && (reduceResult!.RedactionApplied),
                Evidence = evidence,
                Citations = binding.Claims
            };

            var markdown = ReportMarkdownBuilder.Build(request.TargetDate, document, stats, calendarEntries);
            var statsJson = JsonSerializer.Serialize(stats, StatsJsonOptions);
            var redactedMarkdown = _redactor.Redact(markdown);
            var redactedStats = _redactor.Redact(statsJson);
            var redactionApplied = stats.RedactionApplied ||
                                   redactedMarkdown.Count + redactedStats.Count > 0;

            progress?.Report(new ReportGenerationProgress(
                ReportGenerationStage.Persisting,
                90,
                "正在写入日报"));
            var report = await _reports.AppendAsync(
                request.TargetDate,
                redactedMarkdown.Text,
                redactedStats.Text,
                stats.ModelId,
                degraded ? _options.DefaultTier : reduceResult!.Tier,
                redactionApplied,
                request.TriggerSource,
                _clock.UtcNow,
                ct);
            return new ReportGenerationOutcome(report, SkippedExisting: false, FailureReason: null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Daily report generation failed with {ExceptionType}.", ex.GetType().Name);
            return new ReportGenerationOutcome(null, false, $"日报生成失败：{ex.Message}");
        }
    }

    private async Task<(ActivityDigest Digest, IReadOnlyList<ActivityEvent> Events)> CollectAsync(
        EventQuery baseQuery,
        CancellationToken ct)
    {
        var aggregator = new ActivityDigestAggregator(
            _options.TimelineSlotMinutes,
            _options.SamplesPerSlot,
            _options.RepresentativeSampleLimit,
            _options.MaxEventDuration);

        // Segment summaries and project rules need individual events; buffer only when either
        // consumer can use them and never beyond the configured cap.
        var needsEvents = _projects is not null ||
                          (_model.Capability.IsOperational && _options.MaxSegmentsPerReport > 0);
        List<ActivityEvent>? buffered = needsEvents
            ? new List<ActivityEvent>(Math.Min(_options.MaxSegmentationEvents, 4096))
            : null;

        await foreach (var item in _collector.QueryAllAsync(baseQuery, ct))
        {
            aggregator.Add(item);
            if (buffered is not null && buffered.Count < _options.MaxSegmentationEvents)
            {
                buffered.Add(item);
            }
        }

        return (aggregator.Build(), buffered ?? (IReadOnlyList<ActivityEvent>)[]);
    }

    private async Task<ProjectDigest> BuildProjectDigestAsync(
        IReadOnlyList<ActivityEvent> events,
        CancellationToken ct)
    {
        if (_projects is null || events.Count == 0)
        {
            return ProjectDigest.Empty;
        }

        var projects = await _projects.ListProjectsAsync(ct);
        var rules = await _projects.ListRulesAsync(ct);
        var attributions = _projectAttributions is null
            ? null
            : await _projectAttributions.AttributeAsync(events, ct);
        return ProjectDigestBuilder.Build(events, projects, rules, attributions);
    }

    private static ReportProject[] FilterOrBuildProjects(
        IReadOnlyList<ReportProject> modelProjects,
        ProjectDigest digest)
    {
        var known = digest.Projects
            .Select(project => project.ProjectName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var filtered = modelProjects
            .Where(project => known.Contains(project.Name))
            .ToArray();
        return filtered.Length > 0 ? filtered : BuildProjectRows(digest);
    }

    private static ReportProject[] BuildProjectRows(ProjectDigest digest) =>
        digest.Projects
            .Select(project => new ReportProject
            {
                Name = project.ProjectName,
                Summary = $"记录 {project.EventCount} 条活动，活跃约 {project.ActiveMinutes} 分钟。",
                DurationMinutes = project.ActiveMinutes
            })
            .ToArray();

    private async Task<IReadOnlyList<TimelineRow>> SummarizeSegmentsAsync(
        DateOnly date,
        ActivityDigest digest,
        IReadOnlyList<ActivityEvent> events,
        CancellationToken ct)
    {
        if (!_model.Capability.IsOperational || _options.MaxSegmentsPerReport <= 0 || events.Count == 0)
        {
            return [];
        }

        if (digest.EventCount > events.Count)
        {
            _logger.LogInformation(
                "Segment summaries skipped for {Date}: {EventCount} events exceed the {Buffered} buffered set.",
                date,
                digest.EventCount,
                events.Count);
            return [];
        }

        var segments = _segmenter.Segment(events);
        if (segments.Count == 0)
        {
            return [];
        }

        var summarizer = new SegmentActivitySummarizer(
            _model,
            _options.DefaultTier,
            _options.MaxSegmentsPerReport,
            _logger);
        return await summarizer.SummarizeAsync(segments, ct);
    }

    private async Task<IReadOnlyList<CalendarContextEntry>> GetCalendarEntriesAsync(
        DateOnly date,
        CancellationToken ct)
    {
        if (_calendar is null)
        {
            return [];
        }

        try
        {
            return await _calendar.GetAsync(date, date, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Calendar context is optional; a broken source must never block the daily report.
            _logger.LogWarning("Calendar context degraded with {ExceptionType}.", ex.GetType().Name);
            return [];
        }
    }

    private async Task<(DailyReportDocument? Document, ModelCompletionResult? Result)> SummarizeWithRetryAsync(
        DateOnly date,
        ActivityDigest digest,
        IReadOnlyList<TimelineRow> timeline,
        DailyReportStats stats,
        IReadOnlyList<ReportEvidenceItem> evidence,
        ProjectDigest projectDigest,
        IReadOnlyList<CalendarContextEntry> calendarEntries,
        CancellationToken ct)
    {
        if (!_model.Capability.IsOperational)
        {
            return (null, null);
        }

        string? lastSchemaError = null;
        for (var attempt = 0; attempt <= _options.MaxStructuredRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var userPrompt = BuildSummaryPrompt(
                date,
                timeline,
                stats,
                evidence,
                projectDigest,
                calendarEntries,
                lastSchemaError);
            ModelCompletionResult result;
            try
            {
                result = await _model.CompleteAsync(
                    new ModelCompletionRequest(
                        BuildReduceSystemPrompt(),
                        userPrompt,
                        Tier: _options.DefaultTier,
                        Purpose: "report-reduce",
                        Temperature: attempt == 0 ? 0.2 : 0.0,
                        MaxOutputTokens: 4096),
                    ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("Report reduce stage failed with {ExceptionType}.", ex.GetType().Name);
                continue;
            }

            if (ReportJsonSchema.TryParse(result.Text, out var document, out var error))
            {
                return (document, result);
            }

            lastSchemaError = error;
            _logger.LogInformation("Report JSON rejected on attempt {Attempt}: {SchemaError}.", attempt + 1, error);
        }

        return (null, null);
    }

    private static DailyReportStats BuildStats(DateOnly date, ActivityDigest digest)
    {
        var activeMinutes = digest.ActiveMinutesByDay.GetValueOrDefault(date);
        return new DailyReportStats(
            date,
            digest.EventCount,
            digest.TimelineSlots.Count(slot => slot.Date == date),
            activeMinutes,
            new Dictionary<string, int>(digest.AppCounts, StringComparer.OrdinalIgnoreCase),
            new ReportStandup(),
            "pending",
            ModelEndpointTier.LocalOffline.ToString(),
            false);
    }

    private static string BuildReduceSystemPrompt() => $$"""
        你是本机个人活动追踪助手的日报生成器。请根据给定的聚合统计、时间线与证据编号生成简体中文日报。
        只输出一个合法 JSON 对象，不要 Markdown 代码围栏或额外解释。结构必须严格为：
        {{ReportJsonSchema.SchemaDescription}}
        事实必须来自输入；无法确定的计划或阻塞项使用空字符串/空数组。禁止输出密码、密钥、完整路径或个人信息。
        关键成果、项目进展与下一步行动的每一条都必须在句末标注证据编号，如 [E1] 或 [E2, E3]；只能使用输入中出现的编号。
        没有证据支持的结论不要输出；actions 只写从证据中能直接看出的下一步，不要编造计划。timeline 允许为空数组：系统会用确定性时间线补齐缺失时段。如填写，
        只能使用给定时间线中出现过的时段，activity 用一句话说明该时段实际做了什么，不要重复应用名，不得虚构。
        """;

    private static string BuildSummaryPrompt(
        DateOnly date,
        IReadOnlyList<TimelineRow> timeline,
        DailyReportStats stats,
        IReadOnlyList<ReportEvidenceItem> evidence,
        ProjectDigest projectDigest,
        IReadOnlyList<CalendarContextEntry> calendarEntries,
        string? lastSchemaError)
    {
        var builder = new StringBuilder();
        builder.AppendLine(CultureInfo.InvariantCulture, $"日期：{date:yyyy-MM-dd}");
        builder.AppendLine(CultureInfo.InvariantCulture,
            $"事件数：{stats.EventCount}，活跃时段：{stats.SegmentCount}，活跃分钟：{stats.ActiveMinutes}");
        builder.AppendLine(CultureInfo.InvariantCulture,
            $"应用分布：{string.Join(", ", stats.AppCounts.OrderByDescending(pair => pair.Value).Take(15).Select(pair => $"{pair.Key}={pair.Value}"))}");
        builder.AppendLine("时间线（系统统计，含窗口标题与时长，可直接引用）：");
        foreach (var row in timeline)
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"- {ReportTimelineBuilder.FormatTime(row)} {row.Text}");
        }

        if (projectDigest.HasProjects)
        {
            builder.AppendLine("项目规则归因（projects 只能使用以下项目名；不要发明新项目）：");
            foreach (var project in projectDigest.Projects.Take(12))
            {
                var titles = project.TopTitles.Count == 0
                    ? string.Empty
                    : $"；代表标题：{string.Join(" / ", project.TopTitles)}";
                builder.AppendLine(
                    CultureInfo.InvariantCulture,
                    $"- {project.ProjectName}: {project.EventCount} 条，约 {project.ActiveMinutes} 分钟{titles}");
            }
        }

        if (calendarEntries.Count > 0)
        {
            builder.AppendLine("日历背景（只读；不要把尚未发生的会议写成已完成成果，也不要为日历条目编造 [E#] 引用）：");
            foreach (var entry in calendarEntries.Take(20))
            {
                var time = entry is { AllDay: false, StartLocal: { } start, EndLocal: { } end }
                    ? string.Create(
                        CultureInfo.InvariantCulture,
                        $"{start:HH\\:mm}-{end:HH\\:mm}")
                    : "全天";
                var location = string.IsNullOrWhiteSpace(entry.Location) ? string.Empty : $"（{entry.Location}）";
                builder.AppendLine(
                    CultureInfo.InvariantCulture,
                    $"- {time} {entry.Summary}{location}");
            }
        }

        builder.AppendLine("证据（关键成果与项目进展必须引用以下编号；无证据支持的内容不要输出）：");
        foreach (var item in evidence)
        {
            var summary = item.Summary is { Length: > 0 } ? $" | {item.Summary}" : string.Empty;
            builder.AppendLine(CultureInfo.InvariantCulture,
                $"[E{item.Number}] {item.LocalDate} {item.LocalTime} {item.AppName} | {item.Title}{summary}");
        }

        if (!string.IsNullOrEmpty(lastSchemaError))
        {
            builder.AppendLine(CultureInfo.InvariantCulture,
                $"上一次输出未通过校验（{lastSchemaError}）。必须重新输出完整合法 JSON，包含 overview/highlights/projects/standup，timeline 可为空数组。");
        }

        return builder.ToString();
    }

    private static DailyReportDocument BuildDeterministicDocument(
        ActivityDigest digest,
        IReadOnlyList<ReportTimelineItem> timeline,
        IReadOnlyList<TimelineRow> semanticRows,
        DailyReportStats stats,
        ProjectDigest projectDigest)
    {
        var topApps = stats.AppCounts
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Take(4)
            .Select(pair => pair.Key)
            .ToArray();

        var overview = $"本日共记录 {stats.EventCount} 条活动，活跃 {stats.ActiveMinutes} 分钟。" +
                       (topApps.Length > 0 ? $"主要应用为 {string.Join("、", topApps)}。" : string.Empty);

        // Segment summaries are real content; prefer them over the bare "spent time in X" fallback.
        var highlights = semanticRows.Count > 0
            ? semanticRows.Take(4).Select(row => row.Text).ToArray()
            : topApps.Select(app => $"在 {app} 上投入了较长时间").ToArray();

        return new DailyReportDocument
        {
            Overview = overview,
            Highlights = highlights,
            Projects = BuildProjectRows(projectDigest),
            Timeline = timeline,
            Standup = new ReportStandup()
        };
    }
}

internal sealed record DailyReportStats(
    DateOnly LocalDate,
    int EventCount,
    int SegmentCount,
    int ActiveMinutes,
    IReadOnlyDictionary<string, int> AppCounts,
    ReportStandup Standup,
    string ModelId,
    string EndpointTier,
    bool RedactionApplied,
    IReadOnlyList<ReportEvidenceItem>? Evidence = null,
    IReadOnlyList<ReportClaimEvidence>? Citations = null);

internal static class ReportMarkdownBuilder
{
    public static string Build(
        DateOnly date,
        DailyReportDocument document,
        DailyReportStats stats,
        IReadOnlyList<CalendarContextEntry>? calendarEntries = null)
    {
        var builder = new StringBuilder();
        builder.AppendLine(CultureInfo.InvariantCulture, $"# {date:yyyy年MM月dd日} 活动日报");
        builder.AppendLine();
        builder.AppendLine("## 概览");
        builder.AppendLine(document.Overview.Trim());
        builder.AppendLine();
        builder.AppendLine("## 关键成果");
        foreach (var highlight in document.Highlights)
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"- {highlight.Trim()}");
        }

        if (document.Projects.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("## 项目进展");
            builder.AppendLine("| 项目 | 进展 | 时长 |");
            builder.AppendLine("|---|---|---|");
            foreach (var project in document.Projects)
            {
                builder.AppendLine(CultureInfo.InvariantCulture,
                    $"| {EscapeCell(project.Name)} | {EscapeCell(project.Summary)} | {project.DurationMinutes} 分钟 |");
            }
        }

        if (calendarEntries is { Count: > 0 })
        {
            builder.AppendLine();
            builder.AppendLine("## 会议与计划");
            builder.AppendLine("来自本地只读日历，仅作为计划背景，不代表已完成。");
            foreach (var entry in calendarEntries)
            {
                var time = entry is { AllDay: false, StartLocal: { } start, EndLocal: { } end }
                    ? string.Create(CultureInfo.InvariantCulture, $"{start:HH\\:mm}-{end:HH\\:mm}")
                    : "全天";
                var location = string.IsNullOrWhiteSpace(entry.Location)
                    ? string.Empty
                    : $" · {entry.Location}";
                builder.AppendLine(
                    CultureInfo.InvariantCulture,
                    $"- {time} {EscapeCell(entry.Summary)}{location}");
            }
        }

        if (document.Actions.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("## 下一步");
            foreach (var action in document.Actions)
            {
                builder.AppendLine(CultureInfo.InvariantCulture, $"- {action.Trim()}");
            }
        }

        if (document.Timeline.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("## 时间线");
            foreach (var item in document.Timeline)
            {
                builder.AppendLine(CultureInfo.InvariantCulture, $"- `{item.Time}` {item.Activity.Trim()}");
            }
        }

        builder.AppendLine();
        builder.AppendLine("## 站会视图");
        builder.AppendLine(CultureInfo.InvariantCulture, $"- **昨天完成**：{document.Standup.Yesterday}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"- **今天计划**：{document.Standup.Today}");
        builder.AppendLine(document.Standup.Blockers.Count == 0
            ? "- **阻塞项**：无"
            : $"- **阻塞项**：{string.Join("；", document.Standup.Blockers)}");

        var citedNumbers = stats.Citations?
            .SelectMany(claim => claim.EvidenceNumbers)
            .Distinct()
            .OrderBy(number => number)
            .ToHashSet();
        var citedEvidence = stats.Evidence?
            .Where(item => citedNumbers is not null && citedNumbers.Contains(item.Number))
            .ToArray();
        if (citedEvidence is { Length: > 0 })
        {
            builder.AppendLine();
            builder.AppendLine("## 证据");
            foreach (var item in citedEvidence)
            {
                var title = string.IsNullOrWhiteSpace(item.Title) ? string.Empty : $" · {item.Title}";
                builder.AppendLine(CultureInfo.InvariantCulture,
                    $"- [E{item.Number}] {item.LocalTime} {item.AppName}{title}");
            }
        }

        builder.AppendLine();
        builder.AppendLine("---");
        builder.AppendLine(CultureInfo.InvariantCulture,
            $"统计：{stats.EventCount} 条事件 · {stats.SegmentCount} 个活跃时段 · {stats.ActiveMinutes} 分钟活跃 · 模型 `{stats.ModelId}` · 档位 {stats.EndpointTier} · 脱敏 {(stats.RedactionApplied ? "已应用" : "未触发")}");
        return builder.ToString();
    }

    private static string EscapeCell(string value) => value.Replace("|", "\\|", StringComparison.Ordinal).Trim();
}
