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

    /// <summary>Representative samples kept per timeline slot.</summary>
    public int SamplesPerSlot { get; init; } = 3;

    /// <summary>Representative events reserved for the model summary prompt.</summary>
    public int RepresentativeSampleLimit { get; init; } = 60;

    /// <summary>Upper bound on a single event's active-minute span (guards against pathological timestamps).</summary>
    public TimeSpan MaxEventDuration { get; init; } = TimeSpan.FromHours(2);
}

/// <summary>
/// Deterministic aggregation, structured reduce, schema validation and versioned persistence.
/// Statistics are computed over the complete event set (no LIMIT or segment truncation); the model
/// only writes the prose summary from the aggregate, so its call count stays at 1-3 regardless of
/// how many events were captured. When the model is unavailable or keeps failing schema validation,
/// the report degrades to a deterministic summary instead of producing a failed/empty report.
/// </summary>
public sealed class ReportGenerationRunner : IReportGenerationRunner
{
    private static readonly JsonSerializerOptions StatsJsonOptions = new() { WriteIndented = false };
    private readonly IEventRepository _events;
    private readonly IModelGateway _model;
    private readonly IReportRepository _reports;
    private readonly IClock _clock;
    private readonly ITextRedactor _redactor;
    private readonly ReportGenerationOptions _options;
    private readonly ILogger<ReportGenerationRunner> _logger;
    private readonly ReportEventCollector _collector;

    public ReportGenerationRunner(
        IEventRepository events,
        IModelGateway model,
        IReportRepository reports,
        IClock clock,
        ITextRedactor redactor,
        ReportGenerationOptions options,
        ILogger<ReportGenerationRunner> logger)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(reports);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(redactor);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _events = events;
        _model = model;
        _reports = reports;
        _clock = clock;
        _redactor = redactor;
        _options = options;
        _logger = logger;
        _collector = new ReportEventCollector(events, options.EventPageSize);
    }

    public async Task<ReportGenerationOutcome> GenerateAsync(ReportJobRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var existing = await _reports.GetLatestAsync(request.TargetDate, ct);
        if (existing is not null && !request.ForceOverwrite)
        {
            return new ReportGenerationOutcome(existing, SkippedExisting: true, FailureReason: null);
        }

        try
        {
            var digest = await CollectAndAggregateAsync(
                new EventQuery(LocalDate: request.TargetDate),
                ct);

            if (digest.EventCount == 0)
            {
                return new ReportGenerationOutcome(null, false, "该日期没有可生成日报的活动记录。");
            }

            var stats = BuildStats(request.TargetDate, digest);
            var timeline = BuildTimeline(request.TargetDate, digest);
            var (document, reduceResult) = await SummarizeWithRetryAsync(request.TargetDate, digest, timeline, stats, ct);

            var degraded = document is null || reduceResult is null;
            if (document is null)
            {
                document = BuildDeterministicDocument(digest, timeline, stats);
            }
            else
            {
                // The deterministic timeline guarantees whole-day coverage even when the model
                // returns a sparse or partial timeline.
                document = new DailyReportDocument
                {
                    Overview = document.Overview,
                    Highlights = document.Highlights,
                    Projects = document.Projects,
                    Timeline = timeline,
                    Standup = document.Standup
                };
            }

            stats = stats with
            {
                Standup = document.Standup,
                ModelId = degraded ? "extractive" : reduceResult!.ModelId,
                EndpointTier = (degraded ? _options.DefaultTier : reduceResult!.Tier).ToString(),
                RedactionApplied = !degraded && (reduceResult!.RedactionApplied)
            };

            var markdown = ReportMarkdownBuilder.Build(request.TargetDate, document, stats);
            var statsJson = JsonSerializer.Serialize(stats, StatsJsonOptions);
            var redactedMarkdown = _redactor.Redact(markdown);
            var redactedStats = _redactor.Redact(statsJson);
            var redactionApplied = stats.RedactionApplied ||
                                   redactedMarkdown.Count + redactedStats.Count > 0;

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
            return new ReportGenerationOutcome(null, false, $"日报生成失败（{ex.GetType().Name}）。");
        }
    }

    private async Task<ActivityDigest> CollectAndAggregateAsync(EventQuery baseQuery, CancellationToken ct)
    {
        var aggregator = new ActivityDigestAggregator(
            _options.TimelineSlotMinutes,
            _options.SamplesPerSlot,
            _options.RepresentativeSampleLimit,
            _options.MaxEventDuration);

        await foreach (var item in _collector.QueryAllAsync(baseQuery, ct))
        {
            aggregator.Add(item);
        }

        return aggregator.Build();
    }

    private async Task<(DailyReportDocument? Document, ModelCompletionResult? Result)> SummarizeWithRetryAsync(
        DateOnly date,
        ActivityDigest digest,
        IReadOnlyList<ReportTimelineItem> timeline,
        DailyReportStats stats,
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
            var userPrompt = BuildSummaryPrompt(date, digest, timeline, stats, lastSchemaError);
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

    private static ReportTimelineItem[] BuildTimeline(DateOnly date, ActivityDigest digest)
    {
        return digest.TimelineSlots
            .Where(slot => slot.Date == date)
            .Select(slot => new ReportTimelineItem
            {
                Time = slot.Start.ToString("HH:mm", CultureInfo.InvariantCulture),
                Activity = string.Join("、", slot.AppCounts.OrderByDescending(pair => pair.Value).Take(3).Select(pair => pair.Key))
            })
            .ToArray();
    }

    private static string BuildReduceSystemPrompt() => $$"""
        你是本机个人活动追踪助手的日报生成器。请根据给定的聚合统计、时间线与代表性记录生成简体中文日报。
        只输出一个合法 JSON 对象，不要 Markdown 代码围栏或额外解释。结构必须严格为：
        {{ReportJsonSchema.SchemaDescription}}
        事实必须来自输入；无法确定的计划或阻塞项使用空字符串/空数组。禁止输出密码、密钥、完整路径或个人信息。
        timeline 字段请沿用给定时间线（可精简，但不要新增虚构时段）。
        """;

    private static string BuildSummaryPrompt(
        DateOnly date,
        ActivityDigest digest,
        IReadOnlyList<ReportTimelineItem> timeline,
        DailyReportStats stats,
        string? lastSchemaError)
    {
        var builder = new StringBuilder();
        builder.AppendLine(CultureInfo.InvariantCulture, $"日期：{date:yyyy-MM-dd}");
        builder.AppendLine(CultureInfo.InvariantCulture,
            $"事件数：{stats.EventCount}，活跃时段：{stats.SegmentCount}，活跃分钟：{stats.ActiveMinutes}");
        builder.AppendLine(CultureInfo.InvariantCulture,
            $"应用分布：{string.Join(", ", stats.AppCounts.OrderByDescending(pair => pair.Value).Take(15).Select(pair => $"{pair.Key}={pair.Value}"))}");
        builder.AppendLine("时间线：");
        foreach (var item in timeline)
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"- {item.Time} {item.Activity}");
        }

        builder.AppendLine("代表性记录：");
        foreach (var item in digest.RepresentativeEvents)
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

        if (!string.IsNullOrEmpty(lastSchemaError))
        {
            builder.AppendLine(CultureInfo.InvariantCulture,
                $"上一次输出未通过校验（{lastSchemaError}）。必须重新输出完整合法 JSON，包含 overview/highlights/projects/timeline/standup。");
        }

        return builder.ToString();
    }

    private static DailyReportDocument BuildDeterministicDocument(
        ActivityDigest digest,
        IReadOnlyList<ReportTimelineItem> timeline,
        DailyReportStats stats)
    {
        var topApps = stats.AppCounts
            .OrderByDescending(pair => pair.Value)
            .Take(4)
            .Select(pair => pair.Key)
            .ToArray();

        var overview = $"本日共记录 {stats.EventCount} 条活动，活跃 {stats.ActiveMinutes} 分钟。" +
                       (topApps.Length > 0 ? $"主要应用为 {string.Join("、", topApps)}。" : string.Empty);

        var highlights = topApps
            .Select(app => $"在 {app} 上投入了较长时间")
            .ToArray();

        return new DailyReportDocument
        {
            Overview = overview,
            Highlights = highlights,
            Projects = [],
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
    bool RedactionApplied);

internal static class ReportMarkdownBuilder
{
    public static string Build(DateOnly date, DailyReportDocument document, DailyReportStats stats)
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
        builder.AppendLine();
        builder.AppendLine("---");
        builder.AppendLine(CultureInfo.InvariantCulture,
            $"统计：{stats.EventCount} 条事件 · {stats.SegmentCount} 个活跃时段 · {stats.ActiveMinutes} 分钟活跃 · 模型 `{stats.ModelId}` · 档位 {stats.EndpointTier} · 脱敏 {(stats.RedactionApplied ? "已应用" : "未触发")}");
        return builder.ToString();
    }

    private static string EscapeCell(string value) => value.Replace("|", "\\|", StringComparison.Ordinal).Trim();
}
