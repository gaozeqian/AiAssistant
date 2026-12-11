using System.Globalization;
using System.Text;
using System.Text.Json;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using Microsoft.Extensions.Logging;

namespace AiAssistant.Summarization;

/// <summary>Weekly/arbitrary-range report with deterministic stats, optional local model overview and Markdown export.</summary>
public sealed class ActivityRangeReportService : IRangeReportService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };
    private readonly IModelGateway _model;
    private readonly ITextRedactor _redactor;
    private readonly ILogger<ActivityRangeReportService> _logger;
    private readonly ModelEndpointTier _tier;
    private readonly ReportGenerationOptions _options;
    private readonly ReportEventCollector _collector;
    private readonly AppCategoryCatalog _categories;
    private readonly IProjectRepository? _projects;
    private readonly ProjectAttributionService? _projectAttributions;
    private readonly ICalendarContextProvider? _calendar;

    public ActivityRangeReportService(
        IEventRepository events,
        IModelGateway model,
        ITextRedactor redactor,
        ILogger<ActivityRangeReportService> logger,
        ModelEndpointTier tier = ModelEndpointTier.LocalOffline,
        ReportGenerationOptions? options = null,
        AppCategoryCatalog? categories = null,
        IProjectRepository? projects = null,
        ProjectAttributionService? projectAttributions = null,
        ICalendarContextProvider? calendar = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(redactor);
        ArgumentNullException.ThrowIfNull(logger);
        _model = model;
        _redactor = redactor;
        _logger = logger;
        _tier = tier;
        _options = options ?? new ReportGenerationOptions();
        _collector = new ReportEventCollector(events, _options.EventPageSize);
        _categories = categories ?? new AppCategoryCatalog();
        _projects = projects;
        _projectAttributions = projectAttributions;
        _calendar = calendar;
    }

    public async Task<RangeReport> GenerateAsync(
        DateOnly fromDate,
        DateOnly toDate,
        CancellationToken ct)
    {
        if (toDate < fromDate)
        {
            (fromDate, toDate) = (toDate, fromDate);
        }

        var (digest, projectEvents) = await CollectAndAggregateAsync(fromDate, toDate, ct);
        var projectDigest = await BuildProjectDigestAsync(projectEvents, ct);
        var daily = BuildDailyStats(digest, fromDate, toDate);
        var spanDays = toDate.DayNumber - fromDate.DayNumber + 1;
        ActivityDigest? previous = null;
        if (spanDays is > 0 and <= 31)
        {
            var previousTo = fromDate.AddDays(-1);
            var previousFrom = previousTo.AddDays(-(spanDays - 1));
            (previous, _) = await CollectAndAggregateAsync(previousFrom, previousTo, ct);
        }

        if (digest.EventCount == 0)
        {
            const string empty = "# 区间活动报告\n\n该区间没有可用的本地活动记录。";
            return new RangeReport(fromDate, toDate, empty, "{}", daily, "none", true, "no-evidence");
        }

        var calendarEntries = await GetCalendarEntriesAsync(fromDate, toDate, ct);
        var overview = BuildDeterministicOverview(daily, digest);
        var categoryStats = BuildCategoryStats(digest);
        var focus = FocusScoreCalculator.Compute(digest, _categories);
        var insights = BuildInsights(toDate, digest, previous);
        insights.Insert(0, new WeeklyInsight(
            "focus",
            "专注度",
            focus.Summary,
            toDate,
            EvidenceCount: focus.Score));
        foreach (var recommendation in focus.Recommendations)
        {
            insights.Add(new WeeklyInsight(
                "focus-recommendation",
                recommendation.Title,
                recommendation.Detail,
                recommendation.EvidenceDate ?? toDate,
                recommendation.AppName,
                recommendation.Source,
                recommendation.EvidenceCount));
        }

        var modelId = "extractive";
        var degraded = false;
        string? degradedReason = null;
        try
        {
            if (_model.Capability.IsOperational)
            {
                var prompt = BuildModelPrompt(fromDate, toDate, daily, digest, calendarEntries);
                var response = await _model.CompleteAsync(
                    new ModelCompletionRequest(
                        "你是本机活动周报助手。只根据给定统计与记录写 2-3 段简体中文总结，不编造，不输出 Markdown 表格。",
                        prompt,
                        Tier: _tier,
                        Purpose: "range-report",
                        Temperature: 0.2,
                        MaxOutputTokens: 900),
                    ct);
                if (!string.IsNullOrWhiteSpace(response.Text))
                {
                    overview = response.Text.Trim();
                    modelId = response.ModelId;
                }
                else
                {
                    degraded = true;
                    degradedReason = "empty-model-response";
                }
            }
            else
            {
                degraded = true;
                degradedReason = "model-unavailable";
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Range report model summary degraded with {ExceptionType}.", ex.GetType().Name);
            degraded = true;
            degradedReason = "model-unavailable";
        }

        var markdown = BuildMarkdown(
            fromDate,
            toDate,
            overview,
            daily,
            digest,
            modelId,
            degraded,
            categoryStats,
            insights,
            projectDigest,
            calendarEntries);
        var redacted = _redactor.Redact(markdown);
        var statsJson = JsonSerializer.Serialize(
            new
            {
                FromDate = fromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ToDate = toDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                EventCount = digest.EventCount,
                DailyStats = daily,
                ModelId = modelId,
                Degraded = degraded,
                CategoryStats = categoryStats,
                Insights = insights,
                Projects = projectDigest.Projects,
                Focus = focus,
                HourlyActivity = digest.HourlyActivity,
                AppTransitions = digest.AppTransitions,
                ContextSwitchCount = digest.ContextSwitchCount
            },
            JsonOptions);
        return new RangeReport(
            fromDate,
            toDate,
            redacted.Text,
            _redactor.Redact(statsJson).Text,
            daily,
            modelId,
            degraded,
            degradedReason,
            categoryStats,
            insights,
            digest.HourlyActivity,
            digest.AppTransitions,
            digest.ContextSwitchCount,
            focus);
    }

    private async Task<(ActivityDigest Digest, IReadOnlyList<ActivityEvent> Events)> CollectAndAggregateAsync(
        DateOnly fromDate,
        DateOnly toDate,
        CancellationToken ct)
    {
        var aggregator = new ActivityDigestAggregator(
            _options.TimelineSlotMinutes,
            _options.SamplesPerSlot,
            _options.RepresentativeSampleLimit,
            _options.MaxEventDuration);
        List<ActivityEvent>? events = _projects is null
            ? null
            : new List<ActivityEvent>(Math.Min(_options.MaxSegmentationEvents, 4096));

        await foreach (var item in _collector.QueryAllAsync(
                           new EventQuery(FromLocalDate: fromDate, ToLocalDate: toDate),
                           ct))
        {
            aggregator.Add(item);
            if (events is not null && events.Count < _options.MaxSegmentationEvents)
            {
                events.Add(item);
            }
        }

        return (aggregator.Build(), events ?? []);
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

    private static List<DailyActivityStat> BuildDailyStats(
        ActivityDigest digest,
        DateOnly fromDate,
        DateOnly toDate)
    {
        var result = new List<DailyActivityStat>();
        for (var date = fromDate; date <= toDate; date = date.AddDays(1))
        {
            var eventCount = digest.EventCountByDay.GetValueOrDefault(date);
            var activeMinutes = digest.ActiveMinutesByDay.GetValueOrDefault(date);
            var apps = digest.AppCountsByDay.TryGetValue(date, out var dayApps)
                ? new Dictionary<string, int>(dayApps, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            result.Add(new DailyActivityStat(date, eventCount, activeMinutes, apps));
        }

        return result;
    }

    private static string BuildDeterministicOverview(
        IReadOnlyList<DailyActivityStat> daily,
        ActivityDigest digest)
    {
        var totalMinutes = daily.Sum(item => item.ActiveMinutes);
        var activeDays = daily.Count(item => item.EventCount > 0);
        var topApps = digest.AppCounts
            .OrderByDescending(pair => pair.Value)
            .Take(4)
            .Select(pair => $"{pair.Key}（{pair.Value} 条）");
        return $"该区间共记录 {digest.EventCount} 条活动，活跃 {activeDays} 天，累计活跃约 {totalMinutes} 分钟。" +
               $"主要应用为 {string.Join("、", topApps)}。";
    }

    private async Task<IReadOnlyList<CalendarContextEntry>> GetCalendarEntriesAsync(
        DateOnly fromDate,
        DateOnly toDate,
        CancellationToken ct)
    {
        if (_calendar is null)
        {
            return [];
        }

        try
        {
            return await _calendar.GetAsync(fromDate, toDate, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Range calendar context degraded with {ExceptionType}.", ex.GetType().Name);
            return [];
        }
    }

    private static string BuildModelPrompt(
        DateOnly fromDate,
        DateOnly toDate,
        IReadOnlyList<DailyActivityStat> daily,
        ActivityDigest digest,
        IReadOnlyList<CalendarContextEntry> calendarEntries)
    {
        var builder = new StringBuilder();
        builder.AppendLine(CultureInfo.InvariantCulture, $"区间：{fromDate:yyyy-MM-dd} 至 {toDate:yyyy-MM-dd}");
        builder.AppendLine("每日统计：");
        foreach (var item in daily)
        {
            builder.AppendLine(CultureInfo.InvariantCulture,
                $"- {item.Date:yyyy-MM-dd}: {item.EventCount} 条, {item.ActiveMinutes} 分钟, 应用 {string.Join(",", item.AppCounts.OrderByDescending(kv => kv.Value).Take(6).Select(kv => $"{kv.Key}={kv.Value}"))}");
        }

        builder.AppendLine("时间线（系统统计，含窗口标题与时长，可直接引用）：");
        foreach (var row in ReportTimelineBuilder.BuildSlotRows(digest))
        {
            builder.AppendLine(CultureInfo.InvariantCulture,
                $"- {row.Date:yyyy-MM-dd} {ReportTimelineBuilder.FormatTime(row)} {row.Text}");
        }

        builder.AppendLine("代表性记录：");
        foreach (var item in digest.RepresentativeEvents.Take(30))
        {
            var text = (item.Summary ?? item.ExtractedText ?? string.Empty)
                .Replace('\r', ' ')
                .Replace('\n', ' ')
                .Trim();
            if (text.Length > 160)
            {
                text = text[..160];
            }

            builder.AppendLine(CultureInfo.InvariantCulture,
                $"- {item.Timestamp.LocalDate:yyyy-MM-dd} {item.AppName} | {item.WindowTitle} | {text}");
        }

        if (calendarEntries.Count > 0)
        {
            builder.AppendLine("日历背景（只读；仅作计划背景，不要把未来会议写成已完成成果）：");
            foreach (var entry in calendarEntries.Take(40))
            {
                var time = entry is { AllDay: false, StartLocal: { } start, EndLocal: { } end }
                    ? string.Create(CultureInfo.InvariantCulture, $"{start:HH\\:mm}-{end:HH\\:mm}")
                    : "全天";
                builder.AppendLine(
                    CultureInfo.InvariantCulture,
                    $"- {entry.Date:yyyy-MM-dd} {time} {entry.Summary}");
            }
        }

        return builder.ToString();
    }

    private List<CategoryStat> BuildCategoryStats(ActivityDigest digest)
    {
        var counts = new Dictionary<ActivityCategory, int>();
        foreach (var (appName, count) in digest.AppCounts)
        {
            var category = _categories.Resolve(appName);
            counts[category] = counts.GetValueOrDefault(category) + count;
        }

        return counts
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key)
            .Select(pair => new CategoryStat(pair.Key, pair.Value))
            .ToList();
    }

    private List<WeeklyInsight> BuildInsights(
        DateOnly toDate,
        ActivityDigest current,
        ActivityDigest? previous)
    {
        var insights = new List<WeeklyInsight>(3);
        var currentPeak = PeakWindow(current);
        var previousPeak = previous is { EventCount: > 0 } ? PeakWindow(previous) : null;

        string timeShiftDetail;
        if (currentPeak is null)
        {
            timeShiftDetail = "本期没有足够的活动数据。";
        }
        else if (previousPeak is null)
        {
            timeShiftDetail = $"本期高峰时段 {FormatPeak(currentPeak.Value)}；无上一周期数据，未计算迁移。";
        }
        else if (previousPeak.Value.Start == currentPeak.Value.Start)
        {
            timeShiftDetail = $"高峰时段与上期一致（{FormatPeak(currentPeak.Value)}）。";
        }
        else
        {
            var shift = currentPeak.Value.Start - previousPeak.Value.Start;
            var direction = shift > 0 ? "后移" : "前移";
            timeShiftDetail = $"高峰时段 {FormatPeak(currentPeak.Value)}，上期 {FormatPeak(previousPeak.Value)}（{direction} {Math.Abs(shift)} 小时）。";
        }

        insights.Add(new WeeklyInsight("time-shift", "时段迁移", timeShiftDetail, toDate));

        var switchDetail = previous is { EventCount: > 0 }
            ? $"上下文切换 {current.ContextSwitchCount} 次（上期 {previous.ContextSwitchCount} 次）。"
            : $"上下文切换 {current.ContextSwitchCount} 次（无上一周期数据）。";
        insights.Add(new WeeklyInsight(
            "context-switch",
            "上下文切换",
            switchDetail,
            toDate,
            EvidenceCount: current.ContextSwitchCount));

        var deepBlock = current.LongestBlocksByApp.Values
            .Where(block => AppCategoryCatalog.IsDeepWork(_categories.Resolve(block.AppName)))
            .OrderByDescending(block => block.Minutes)
            .ThenBy(block => block.AppName, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        var deepDetail = deepBlock is null
            ? "本期没有形成可识别的深度工作块。"
            : $"最长深度工作块 {deepBlock.Minutes} 分钟（{deepBlock.AppName}，{deepBlock.Date:MM-dd}）。";
        insights.Add(new WeeklyInsight(
            "deep-work",
            "深度工作块",
            deepDetail,
            deepBlock?.Date ?? toDate,
            deepBlock?.AppName,
            Source: null,
            deepBlock?.Minutes ?? 0));

        return insights;
    }

    private static (int Start, int End, int Count)? PeakWindow(ActivityDigest digest)
    {
        if (digest.EventCountByLocalHour.Count == 0)
        {
            return null;
        }

        var bestHour = -1;
        var bestCount = -1;
        for (var hour = 0; hour < 24; hour++)
        {
            var count = 0;
            for (var offset = 0; offset < 3 && hour + offset < 24; offset++)
            {
                count += digest.EventCountByLocalHour.GetValueOrDefault(hour + offset);
            }

            if (count > bestCount)
            {
                bestCount = count;
                bestHour = hour;
            }
        }

        return bestHour < 0 ? null : (bestHour, Math.Min(23, bestHour + 2), bestCount);
    }

    private static string FormatPeak((int Start, int End, int Count) peak) =>
        string.Create(CultureInfo.InvariantCulture, $"{peak.Start:00}:00–{peak.End + 1:00}:00");

    private static string BuildMarkdown(
        DateOnly fromDate,
        DateOnly toDate,
        string overview,
        IReadOnlyList<DailyActivityStat> daily,
        ActivityDigest digest,
        string modelId,
        bool degraded,
        List<CategoryStat> categoryStats,
        List<WeeklyInsight> insights,
        ProjectDigest projectDigest,
        IReadOnlyList<CalendarContextEntry> calendarEntries)
    {
        var builder = new StringBuilder();
        builder.AppendLine(CultureInfo.InvariantCulture, $"# {fromDate:yyyy年MM月dd日} – {toDate:yyyy年MM月dd日} 活动报告");
        builder.AppendLine();
        builder.AppendLine("## 总结");
        builder.AppendLine(overview);
        if (insights.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine(toDate.DayNumber - fromDate.DayNumber == 6 ? "## 周度洞察" : "## 区间洞察");
            foreach (var insight in insights)
            {
                builder.AppendLine(CultureInfo.InvariantCulture, $"- **{insight.Title}**：{insight.Detail}");
            }
        }

        if (projectDigest.HasProjects)
        {
            builder.AppendLine();
            builder.AppendLine("## 项目进展");
            builder.AppendLine("| 项目 | 事件数 | 活跃分钟 | 代表标题 |");
            builder.AppendLine("|---|---|---|---|");
            foreach (var project in projectDigest.Projects)
            {
                var titles = string.Join("、", project.TopTitles);
                builder.AppendLine(CultureInfo.InvariantCulture,
                    $"| {project.ProjectName} | {project.EventCount} | {project.ActiveMinutes} | {titles.Replace("|", "\\|", StringComparison.Ordinal)} |");
            }
        }

        if (calendarEntries.Count > 0)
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
                    $"- {entry.Date:yyyy-MM-dd} {time} {entry.Summary.Replace("|", "\\|", StringComparison.Ordinal)}{location}");
            }
        }

        if (categoryStats.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("## 应用分类");
            builder.AppendLine("| 类别 | 事件数 | 占比 |");
            builder.AppendLine("|---|---|---|");
            foreach (var stat in categoryStats)
            {
                builder.AppendLine(CultureInfo.InvariantCulture,
                    $"| {ActivityCategoryText.Label(stat.Category)} | {stat.EventCount} | {stat.Percent(digest.EventCount)}% |");
            }
        }

        builder.AppendLine();
        builder.AppendLine("## 每日统计");
        builder.AppendLine("| 日期 | 事件数 | 活跃分钟 | 主要应用 |");
        builder.AppendLine("|---|---|---|---|");
        foreach (var item in daily)
        {
            builder.AppendLine(CultureInfo.InvariantCulture,
                $"| {item.Date:yyyy-MM-dd} | {item.EventCount} | {item.ActiveMinutes} | {string.Join("、", item.AppCounts.Keys.Take(4))} |");
        }

        var timelineRows = ReportTimelineBuilder.BuildSlotRows(digest);
        if (timelineRows.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("## 时间线");
            var firstDay = true;
            foreach (var day in timelineRows.GroupBy(row => row.Date))
            {
                if (!firstDay)
                {
                    builder.AppendLine();
                }

                firstDay = false;
                builder.AppendLine(CultureInfo.InvariantCulture, $"### {day.Key:MM-dd}");
                foreach (var row in day)
                {
                    builder.AppendLine(CultureInfo.InvariantCulture,
                        $"- `{ReportTimelineBuilder.FormatTime(row)}` {row.Text}");
                }
            }
        }

        builder.AppendLine();
        builder.AppendLine("## 应用分布");
        foreach (var app in digest.AppCounts
                     .OrderByDescending(pair => pair.Value)
                     .Take(10))
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"- {app.Key}: {app.Value} 条");
        }

        builder.AppendLine();
        builder.AppendLine("---");
        builder.AppendLine(CultureInfo.InvariantCulture,
            $"模型 `{modelId}` · {(degraded ? "统计模式（模型不可用）" : "本地模型摘要")} · 已应用本地脱敏");
        return builder.ToString();
    }
}
