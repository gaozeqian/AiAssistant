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
    public int MaxSegments { get; init; } = 24;
    public int MaxEventsPerSegment { get; init; } = 80;
    public TimeSpan InactivityGap { get; init; } = TimeSpan.FromMinutes(12);
    public ModelEndpointTier DefaultTier { get; init; } = ModelEndpointTier.LocalOffline;
}

/// <summary>
/// Deterministic event segmentation, map summaries, structured reduce, schema validation and versioned persistence.
/// Model failures retain verified statistics and time evidence, with explicit degraded status.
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
    private readonly ActivitySegmenter _segmenter;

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
        _segmenter = new ActivitySegmenter(options.InactivityGap, options.MaxEventsPerSegment);
    }

    public async Task<ReportGenerationOutcome> GenerateAsync(ReportJobRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            var localToday = _clock.Now().LocalDate;
            var existing = await _reports.GetLatestAsync(request.TargetDate, ct);
            var snapshot = await _events.ReadReportSnapshotAsync(request.TargetDate, request.TargetDate, ct);
            var evidence = ReportEvidenceStamp.From(snapshot, request.TargetDate, localToday);
            if (existing is not null && !request.ForceOverwrite && ReportEvidenceStamp.FromDailyStats(existing.StatsJson) == evidence)
            {
                return new ReportGenerationOutcome(existing, SkippedExisting: true, FailureReason: null);
            }

            var events = snapshot.Events;
            if (events.Count == 0 && existing is null)
            {
                return new ReportGenerationOutcome(null, false, "该日期没有可生成日报的活动记录；无法判断是否有实际活动。");
            }

            var daily = ReportActivityStatistics.Build(events, request.TargetDate, request.TargetDate)[0];
            var segments = _segmenter.Segment(events);
            var selected = ReportCoverage.EvenlySpaced(segments, Math.Clamp(_options.MaxSegments, 1, 24)).ToArray();
            var mapped = new List<string>(selected.Length);
            var uncovered = new List<string>();
            var mapRedacted = false;
            foreach (var segment in selected)
            {
                ct.ThrowIfCancellationRequested();
                var label = $"{ReportCoverage.Label(segment.Events[0])}—{ReportCoverage.Label(segment.Events[^1])}";
                try
                {
                    if (_model.Capability.IsOperational)
                    {
                        var response = await _model.CompleteAsync(
                            new ModelCompletionRequest(BuildMapSystemPrompt(), BuildMapUserPrompt(segment),
                                Tier: _options.DefaultTier, Purpose: "report-map", Temperature: 0.2, MaxOutputTokens: 1200), ct);
                        if (!string.IsNullOrWhiteSpace(response.Text))
                        {
                            mapped.Add($"{label}：{ReportCoverage.SingleLine(response.Text, 420)}");
                            mapRedacted |= response.RedactionApplied;
                            continue;
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning("Report map stage failed for segment {SegmentIndex} with {ExceptionType}.",
                        segment.Index, ex.GetType().Name);
                }

                uncovered.Add(label);
            }

            var stats = new DailyReportStats(request.TargetDate, daily.EventCount, segments.Count, daily.ActiveMinutes,
                daily.AppCounts, new ReportStandup(), "extractive", _options.DefaultTier.ToString(), mapRedacted,
                evidence, new DailySummaryCoverage(selected.Length, mapped.Count, segments.Count - selected.Length, uncovered));
            var (document, reduceResult) = mapped.Count > 0
                ? await ReduceWithRetryAsync(request.TargetDate, mapped, stats, ct)
                : (null, null);
            if (document is not null && reduceResult is not null)
            {
                stats = stats with
                {
                    Standup = document.Standup,
                    ModelId = reduceResult.ModelId,
                    EndpointTier = reduceResult.Tier.ToString(),
                    RedactionApplied = reduceResult.RedactionApplied || mapRedacted
                };
            }

            var markdown = ReportMarkdownBuilder.Build(request.TargetDate, document, stats, events);
            var redactedMarkdown = _redactor.Redact(markdown);
            var (safeApps, appRedactions) = ReportCoverage.RedactAppCounts(_redactor, stats.AppCounts);
            var safeYesterday = _redactor.Redact(stats.Standup.Yesterday);
            var safeToday = _redactor.Redact(stats.Standup.Today);
            var safeBlockers = stats.Standup.Blockers.Select(_redactor.Redact).ToArray();
            var redactionApplied = stats.RedactionApplied || redactedMarkdown.Count + appRedactions +
                                   safeYesterday.Count + safeToday.Count + safeBlockers.Sum(item => item.Count) > 0;
            var statsJson = JsonSerializer.Serialize(stats with
            {
                AppCounts = safeApps,
                Standup = new ReportStandup
                {
                    Yesterday = safeYesterday.Text,
                    Today = safeToday.Text,
                    Blockers = safeBlockers.Select(item => item.Text).ToArray()
                },
                RedactionApplied = redactionApplied
            }, StatsJsonOptions);

            var report = await _reports.AppendAsync(
                request.TargetDate,
                redactedMarkdown.Text,
                statsJson,
                stats.ModelId,
                reduceResult?.Tier ?? _options.DefaultTier,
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

    private async Task<(DailyReportDocument? Document, ModelCompletionResult? Result)> ReduceWithRetryAsync(
        DateOnly date,
        IReadOnlyList<string> mappedSummaries,
        DailyReportStats stats,
        CancellationToken ct)
    {
        string? lastSchemaError = null;
        for (var attempt = 0; attempt <= _options.MaxStructuredRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var userPrompt = BuildReduceUserPrompt(date, mappedSummaries, stats, lastSchemaError);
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
                        // A truncated JSON counts as a schema violation; leave headroom for models
                        // that emit reasoning tokens before the structured payload.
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

    private static string BuildMapSystemPrompt() => """
        你是本机个人活动追踪助手的摘要器。请用简体中文概括给定工作片段的实际内容，
        只输出 2-4 句纯文本摘要，不要 JSON、Markdown 标题或猜测不存在的事实。
        不得输出密码、密钥、完整文件路径或个人信息。
        """;

    private static string BuildMapUserPrompt(ActivitySegment segment)
    {
        var builder = new StringBuilder();
        builder.AppendLine(CultureInfo.InvariantCulture, $"片段 {segment.Index + 1}：{ReportCoverage.Label(segment.Events[0])}—{ReportCoverage.Label(segment.Events[^1])}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"应用：{string.Join(", ", segment.AppCounts.Keys.Take(8).Select(app => ReportCoverage.SingleLine(app, 60)))}");
        foreach (var item in ReportCoverage.Representatives(segment.Events, 24))
        {
            builder.AppendLine(CultureInfo.InvariantCulture,
                $"- {ReportCoverage.Label(item)} [{ReportCoverage.SingleLine(item.AppName, 60)}] {ReportCoverage.SingleLine(item.WindowTitle, 100)}: {ReportCoverage.Snippet(item, 160)}");
        }

        return builder.ToString();
    }

    private static string BuildReduceSystemPrompt() => $$"""
        你是本机个人活动追踪助手的日报生成器。请根据分段摘要生成简体中文日报。
        只输出一个合法 JSON 对象，不要 Markdown 代码围栏或额外解释。结构必须严格为：
        {{ReportJsonSchema.SchemaDescription}}
        事实必须来自输入；无法确定的计划或阻塞项使用空字符串/空数组。禁止输出密码、密钥、完整路径或个人信息。
        """;

    private static string BuildReduceUserPrompt(
        DateOnly date,
        IReadOnlyList<string> mappedSummaries,
        DailyReportStats stats,
        string? lastSchemaError)
    {
        var builder = new StringBuilder();
        builder.AppendLine(CultureInfo.InvariantCulture, $"日期：{date:yyyy-MM-dd}");
        builder.AppendLine(CultureInfo.InvariantCulture,
            $"事件数：{stats.EventCount}，片段数：{stats.SegmentCount}，活跃分钟：{stats.ActiveMinutes}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"主要应用：{string.Join(", ", stats.AppCounts.Take(12).Select(kv => $"{ReportCoverage.SingleLine(kv.Key, 60)}={kv.Value}"))}");
        builder.AppendLine("按时间排列的分段摘要（含证据时段；报告已有确定性时间索引，不确定的事项不要补写）：");
        foreach (var summary in mappedSummaries)
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"- {summary}");
        }

        if (!string.IsNullOrEmpty(lastSchemaError))
        {
            builder.AppendLine(CultureInfo.InvariantCulture,
                $"上一次输出未通过校验（{lastSchemaError}）。必须重新输出完整合法 JSON，包含 overview/highlights/projects/timeline/standup。");
        }

        return builder.ToString();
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
    ReportEvidenceStamp Evidence,
    DailySummaryCoverage Coverage);

internal sealed record DailySummaryCoverage(int Selected, int Summarized, int SampledOut, IReadOnlyList<string> FailedTimeRanges);

internal static class ReportMarkdownBuilder
{
    public static string Build(DateOnly date, DailyReportDocument? document, DailyReportStats stats, IReadOnlyList<ActivityEvent> events)
    {
        var builder = new StringBuilder();
        builder.AppendLine(CultureInfo.InvariantCulture, $"# {date:yyyy年MM月dd日} 活动日报");
        builder.AppendLine();
        builder.AppendLine(stats.Evidence.IsPreview ? "> 预览：该日期尚未结束，后续记录可能尚未纳入。" : "> 正式版：基于已结束日期的本地记录快照。");
        builder.AppendLine();
        builder.AppendLine("## 概览");
        if (document is null)
        {
            builder.AppendLine(stats.EventCount == 0
                ? "当前快照没有可用记录；无法判断当日是否有实际活动。"
                : "模型摘要未能生成或验证，以下保留已入库的统计和时段证据。");
        }
        else
        {
            AppendModelNarrative(builder, document);
        }

        builder.AppendLine();
        builder.AppendLine("## 时段证据与覆盖");
        builder.AppendLine("统计覆盖已读取的本地记录；模型摘要使用代表记录，时间索引按有记录的小时分组。未记录的时段不能视为没有活动；活跃时间为估算。");
        if (stats.Coverage.SampledOut > 0)
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"- 摘要分散抽取全日片段；{stats.Coverage.SampledOut} 个片段未送入模型，仍计入统计与时段索引。");
        }

        if (stats.Coverage.FailedTimeRanges.Count > 0)
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"- 摘要缺口：{string.Join("；", stats.Coverage.FailedTimeRanges)}。原有统计与时段证据仍保留。");
        }

        ReportCoverage.AppendTimeIndex(builder, events, samplesPerHour: 2);
        builder.AppendLine();
        builder.AppendLine("---");
        builder.AppendLine(CultureInfo.InvariantCulture,
            $"统计：{stats.EventCount} 条事件 · {stats.SegmentCount} 个片段 · 估算活跃 {stats.ActiveMinutes} 分钟 · 模型 `{stats.ModelId}` · 档位 {stats.EndpointTier} · 脱敏 {(stats.RedactionApplied ? "已应用" : "未触发")}");
        return builder.ToString();
    }

    private static void AppendModelNarrative(StringBuilder builder, DailyReportDocument document)
    {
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
            ? "- **阻塞项**：未从记录确认"
            : $"- **阻塞项**：{string.Join("；", document.Standup.Blockers)}");
    }

    private static string EscapeCell(string value) => value.Replace("|", "\\|", StringComparison.Ordinal).Trim();
}
