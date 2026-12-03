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

    public ActivityRangeReportService(
        IEventRepository events,
        IModelGateway model,
        ITextRedactor redactor,
        ILogger<ActivityRangeReportService> logger,
        ModelEndpointTier tier = ModelEndpointTier.LocalOffline,
        ReportGenerationOptions? options = null)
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

        var digest = await CollectAndAggregateAsync(fromDate, toDate, ct);
        var daily = BuildDailyStats(digest, fromDate, toDate);

        if (digest.EventCount == 0)
        {
            const string empty = "# 区间活动报告\n\n该区间没有可用的本地活动记录。";
            return new RangeReport(fromDate, toDate, empty, "{}", daily, "none", true, "no-evidence");
        }
        var overview = BuildDeterministicOverview(daily, digest);
        var modelId = "extractive";
        var degraded = false;
        string? degradedReason = null;
        try
        {
            if (_model.Capability.IsOperational)
            {
                var prompt = BuildModelPrompt(fromDate, toDate, daily, digest);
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

        var markdown = BuildMarkdown(fromDate, toDate, overview, daily, digest, modelId, degraded);
        var redacted = _redactor.Redact(markdown);
        var statsJson = JsonSerializer.Serialize(
            new
            {
                FromDate = fromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ToDate = toDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                EventCount = digest.EventCount,
                DailyStats = daily,
                ModelId = modelId,
                Degraded = degraded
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
            degradedReason);
    }

    private async Task<ActivityDigest> CollectAndAggregateAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct)
    {
        var aggregator = new ActivityDigestAggregator(
            _options.TimelineSlotMinutes,
            _options.SamplesPerSlot,
            _options.RepresentativeSampleLimit,
            _options.MaxEventDuration);

        await foreach (var item in _collector.QueryAllAsync(
                           new EventQuery(FromLocalDate: fromDate, ToLocalDate: toDate),
                           ct))
        {
            aggregator.Add(item);
        }

        return aggregator.Build();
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

    private static string BuildModelPrompt(
        DateOnly fromDate,
        DateOnly toDate,
        IReadOnlyList<DailyActivityStat> daily,
        ActivityDigest digest)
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

        return builder.ToString();
    }

    private static string BuildMarkdown(
        DateOnly fromDate,
        DateOnly toDate,
        string overview,
        IReadOnlyList<DailyActivityStat> daily,
        ActivityDigest digest,
        string modelId,
        bool degraded)
    {
        var builder = new StringBuilder();
        builder.AppendLine(CultureInfo.InvariantCulture, $"# {fromDate:yyyy年MM月dd日} – {toDate:yyyy年MM月dd日} 活动报告");
        builder.AppendLine();
        builder.AppendLine("## 总结");
        builder.AppendLine(overview);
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
