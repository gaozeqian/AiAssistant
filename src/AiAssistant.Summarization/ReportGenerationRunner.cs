using System.Globalization;
using System.Text;
using System.Text.Json;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.Exceptions;
using Microsoft.Extensions.Logging;

namespace AiAssistant.Summarization;

public sealed class ReportGenerationOptions
{
    public int MaxStructuredRetries { get; init; } = 2;
    public int MaxSegments { get; init; } = 24;
    public int MaxEventsPerSegment { get; init; } = 80;
    public TimeSpan InactivityGap { get; init; } = TimeSpan.FromMinutes(12);
    public ModelEndpointTier DefaultTier { get; init; } = ModelEndpointTier.LocalOffline;

    /// <summary>
    /// 单个批次送入模型的证据字符上限。必须小于端点的单请求上下文窗口（还要留出系统提示与输出），
    /// 否则网关会静默截断批次尾部。
    /// </summary>
    public int ModelBatchBudgetChars { get; init; } = 7_000;

    /// <summary>
    /// 一次报告允许送入模型的证据字符总量，按可接受的单次耗时配置，不是上下文窗口。
    /// 批次数由它与 <see cref="ModelBatchBudgetChars"/> 推导，避免调用方各自硬编码。
    /// 默认值与旧的日报上限一致（24 批 × 7000 字符），周报因此获得与日报相同的证据覆盖。
    /// </summary>
    public int ModelEvidenceBudgetChars { get; init; } = 168_000;

    /// <summary>Derived batch cap: total budget divided by the per-request budget, bounded by <see cref="MaxSegments"/>.</summary>
    public int ModelBatchLimit =>
        Math.Clamp(ModelEvidenceBudgetChars / Math.Max(1_000, ModelBatchBudgetChars), 1, Math.Max(1, MaxSegments));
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
            if (existing is not null && !request.ForceOverwrite && ReportEvidenceStamp.FromDailyStats(existing.StatsJson) == evidence &&
                !CanRetrySummary(existing, _clock.UtcNow))
            {
                return new ReportGenerationOutcome(existing, SkippedExisting: true, FailureReason: null);
            }

            var events = snapshot.Events;
            if (events.Count == 0)
            {
                // 空快照一律不落库：existing 可能是删除提交前读到的陈旧值，此时写入会产生
                // 用户刚删除的日期又长出一份空报告的竞态。
                return existing is null
                    ? new ReportGenerationOutcome(null, false, "该日期没有可生成日报的活动记录；无法判断是否有实际活动。")
                    : new ReportGenerationOutcome(existing, SkippedExisting: true, FailureReason: null);
            }

            var daily = ReportActivityStatistics.Build(events, request.TargetDate, request.TargetDate)[0];
            var segments = _segmenter.Segment(events);
            var batches = segments.SelectMany(segment => segment.Events)
                .GroupBy(item => (item.Timestamp.ToCapturedLocalTime().Hour, item.Timestamp.UtcOffsetMinutes))
                .SelectMany(group => ReportCoverage.BuildBatches(group, _options.ModelBatchBudgetChars)).ToArray();
            // Bound all model work on a single job. Unsent batches still have a deterministic time index.
            var selected = ReportCoverage.EvenlySpaced(batches, _options.ModelBatchLimit).ToArray();
            var mapped = new List<string>(selected.Length);
            var uncovered = new List<string>();
            var submitted = 0;
            var summarized = 0;
            var failed = 0;
            var skipped = 0;
            var mapRedacted = false;
            var circuitOpen = selected.Length == 0 || !await ReportCoverage.CanSummarizeAsync(_model, ct);
            foreach (var batch in selected)
            {
                ct.ThrowIfCancellationRequested();
                var label = $"{ReportCoverage.Label(batch.Events[0])}—{ReportCoverage.Label(batch.Events[^1])}";
                if (circuitOpen)
                {
                    skipped++;
                    uncovered.Add(label);
                    continue;
                }

                submitted += batch.Events.Length;
                try
                {
                    var response = await _model.CompleteAsync(
                        new ModelCompletionRequest(BuildMapSystemPrompt(), batch.Text,
                            Tier: _options.DefaultTier, Purpose: "report-map", Temperature: 0.2, MaxOutputTokens: 1200), ct);
                    if (!string.IsNullOrWhiteSpace(response.Text))
                    {
                        mapped.Add($"{label}：{ReportCoverage.SingleLine(response.Text, 420)}");
                        summarized += batch.Events.Length;
                        mapRedacted |= response.RedactionApplied;
                        continue;
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is OperationCanceledException or TimeoutException)
                {
                    // HTTP timeout cancels the request token internally, not this job's token.
                    circuitOpen = true;
                    _logger.LogWarning("Report map endpoint timed out; keeping deterministic evidence.");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning("Report map stage failed with {ExceptionType}.", ex.GetType().Name);
                }

                failed++;
                uncovered.Add(label);
            }

            var input = ReportCoverage.Measure(events, submitted, summarized, failed, skipped);
            var stats = new DailyReportStats(request.TargetDate, daily.EventCount, daily.SystemEventCount, segments.Count,
                daily.ActiveMinutes, daily.AppCounts, new ReportStandup(), "extractive", _options.DefaultTier.ToString(),
                mapRedacted, evidence,
                new DailySummaryCoverage(selected.Length, mapped.Count, batches.Length - selected.Length, uncovered),
                input, ReportSummaryStatus.NoEvidence);
            // 部分批次成功时仍然尝试 reduce：丢掉已拿到的分段摘要只会让报告无谓退化。
            var (document, reduceResult) = mapped.Count > 0
                ? await ReduceWithRetryAsync(request.TargetDate, mapped, stats, ct)
                : (null, null);
            // 降级重试次数必须跨证据版本累计，否则迟到数据每次都把 attempts 重置为 1。
            var previousStatus = existing is not null && !request.ForceOverwrite
                ? ReportSummaryStatus.FromDailyStats(existing.StatsJson) : null;
            stats = stats with
            {
                SummaryStatus = input.EvidenceEvents == 0 ? ReportSummaryStatus.NoEvidence
                    : document is not null && uncovered.Count == 0 ? ReportSummaryStatus.Complete
                    : ReportSummaryStatus.Retryable(_clock.UtcNow).AfterPreviousFailure(previousStatus, _clock.UtcNow)
            };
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
                snapshot,
                ct);
            return new ReportGenerationOutcome(report, SkippedExisting: false, FailureReason: null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ReportEvidenceDeletedException ex)
        {
            return new ReportGenerationOutcome(null, false, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Daily report generation failed with {ExceptionType}.", ex.GetType().Name);
            return new ReportGenerationOutcome(null, false, $"日报生成失败（{ex.GetType().Name}）。");
        }
    }

    public bool CanRetrySummary(DailyReport report, DateTimeOffset now) =>
        ReportSummaryStatus.FromDailyStats(report.StatsJson)?.CanRetry(now) == true;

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
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is OperationCanceledException or TimeoutException)
            {
                _logger.LogWarning("Report reduce endpoint timed out; keeping deterministic evidence.");
                return (null, null);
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
    int SystemEventCount,
    int SegmentCount,
    int ActiveMinutes,
    IReadOnlyDictionary<string, int> AppCounts,
    ReportStandup Standup,
    string ModelId,
    string EndpointTier,
    bool RedactionApplied,
    ReportEvidenceStamp Evidence,
    DailySummaryCoverage Coverage,
    ReportInputCoverage InputCoverage,
    ReportSummaryStatus SummaryStatus);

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
        builder.AppendLine("统计覆盖已读取的本地记录；时间索引按有记录的小时分组。未记录的时段不能视为没有活动；活跃时间为估算。");
        ReportCoverage.AppendModelCoverage(builder, stats.InputCoverage);
        if (stats.Coverage.SampledOut > 0)
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"- {stats.Coverage.SampledOut} 个批次超出本次摘要预算，仍计入统计与时段索引。");
        }

        if (stats.Coverage.FailedTimeRanges.Count > 0)
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"- 摘要缺口：{string.Join("；", stats.Coverage.FailedTimeRanges)}。原有统计与时段证据仍保留。");
        }

        ReportCoverage.AppendTimeIndex(builder, events, samplesPerHour: 2);
        builder.AppendLine();
        builder.AppendLine("---");
        var systemNote = stats.SystemEventCount == 0
            ? string.Empty
            : $"（另有 {stats.SystemEventCount} 条系统控制记录未计入）";
        builder.AppendLine(CultureInfo.InvariantCulture,
            $"统计：{stats.EventCount} 条活动{systemNote} · {stats.SegmentCount} 个片段 · 估算活跃 {stats.ActiveMinutes} 分钟 · 模型 `{stats.ModelId}` · 档位 {stats.EndpointTier} · 脱敏 {(stats.RedactionApplied ? "已应用" : "未触发")}");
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
            builder.AppendLine("| 项目 | 进展（模型概括） | 时长 |");
            builder.AppendLine("|---|---|---|");
            foreach (var project in document.Projects)
            {
                builder.AppendLine(CultureInfo.InvariantCulture,
                    $"| {EscapeCell(project.Name)} | {EscapeCell(project.Summary)} | 未核实 |");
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
