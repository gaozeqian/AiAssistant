using System.Globalization;
using System.Text;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;

namespace AiAssistant.Summarization;

/// <summary>Report-only, bounded textual evidence. Statistics never use these samples.</summary>
internal static class ReportCoverage
{
    private const int MaxPauseMarkerLines = 12;
    private const int MaxGapReasonLines = 8;
    private const int MaxGapMarkerIds = 3;

    internal static IEnumerable<T> EvenlySpaced<T>(IReadOnlyList<T> source, int limit)
    {
        if (limit <= 0 || source.Count == 0)
        {
            yield break;
        }

        var count = Math.Min(source.Count, limit);
        for (var index = 0; index < count; index++)
        {
            var position = count == 1 ? 0 : (int)((long)index * (source.Count - 1) / (count - 1));
            yield return source[position];
        }
    }

    internal static string Label(ActivityEvent item) => item.Timestamp.ToCapturedLocalTime().ToString("HH:mm zzz", CultureInfo.InvariantCulture);

    internal static string SingleLine(string? value, int limit)
    {
        var text = (value ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        return text.Length > limit ? text[..limit] : text;
    }

    internal static string Snippet(ActivityEvent item, int limit) =>
        SingleLine(string.IsNullOrWhiteSpace(item.Summary) ? item.ExtractedText : item.Summary, limit);

    // Include all events whenever they fit. Batch by the full prompt budget (including margins
    // for context/counts) so the model gateway cannot silently drop the end of a batch.
    internal static ReportInputBatch[] BuildBatches(IEnumerable<ActivityEvent> events, int batchBudgetChars)
    {
        var batchBudget = Math.Max(1_000, batchBudgetChars);
        var result = new List<ReportInputBatch>();
        var items = new List<ActivityEvent>();
        var text = new StringBuilder();
        foreach (var item in events.Where(item => item.Source != SourceKind.SystemControl))
        {
            var row = FormattableString.Invariant($"- {item.Timestamp.LocalDate:yyyy-MM-dd} {Label(item)} [{SingleLine(item.Id, 75)}] {SingleLine(item.AppName, 60)} | {SingleLine(item.WindowTitle, 120)} | {Snippet(item, 230)}");
            if (items.Count > 0 && text.Length + row.Length + 2 > batchBudget)
            {
                result.Add(new ReportInputBatch(items.ToArray(), text.ToString()));
                items.Clear();
                text.Clear();
            }

            items.Add(item);
            text.AppendLine(row);
        }

        if (items.Count > 0)
        {
            result.Add(new ReportInputBatch(items.ToArray(), text.ToString()));
        }

        return result.ToArray();
    }

    internal static ReportInputCoverage Measure(
        IReadOnlyList<ActivityEvent> events, int submitted, int summarized, int failed, int skipped)
    {
        var activity = events.Where(item => item.Source != SourceKind.SystemControl).ToArray();
        return new ReportInputCoverage(activity.Length, submitted, summarized,
            activity.Count(item => string.IsNullOrWhiteSpace(item.Summary) && string.IsNullOrWhiteSpace(item.ExtractedText)),
            activity.Count(item => item.WindowTitle.Length > 120 ||
                (string.IsNullOrWhiteSpace(item.Summary) ? item.ExtractedText?.Length : item.Summary.Length) > 230),
            failed, skipped);
    }

    internal static async Task<bool> CanSummarizeAsync(IModelGateway model, CancellationToken ct)
    {
        if (model.Capability.IsOperational)
        {
            return true;
        }

        using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probe.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            return (await model.ProbeAsync(probe.Token)).ChatAvailable;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace("Summarization.ReportCoverage.Probe", ex);
            return false;
        }
    }

    internal static void AppendModelCoverage(StringBuilder builder, ReportInputCoverage coverage) =>
        builder.AppendLine(CultureInfo.InvariantCulture,
            $"- 活动证据 {coverage.EvidenceEvents} 条；提交模型 {coverage.SubmittedEvents} 条，获得批次摘要 {coverage.SummarizedEvents} 条；无正文 {coverage.WithoutText} 条、来源标题/正文超出单条预算 {coverage.TruncatedText} 条、摘要失败批次 {coverage.FailedBatches} 个、因端点不可用未提交批次 {coverage.SkippedBatches} 个。批次成功不代表每条记录都出现在叙述里。");

    internal static ActivityEvent[] Representatives(IReadOnlyList<ActivityEvent> ordered, int limit)
    {
        var candidates = ordered.Where(item => item.Source != SourceKind.SystemControl)
            .DistinctBy(item => (item.AppName, item.WindowTitle, Snippet(item, 160))).ToArray();
        return EvenlySpaced(candidates, limit).ToArray();
    }

    internal static void AppendTimeIndex(StringBuilder output, IReadOnlyList<ActivityEvent> events, int samplesPerHour)
    {
        var activity = events.Where(item => item.Source != SourceKind.SystemControl).ToArray();
        if (activity.Length == 0)
        {
            output.AppendLine("- 无可用活动记录；无法判断是否有实际活动。");
        }
        else
        {
            var missingText = activity.Count(item => string.IsNullOrWhiteSpace(item.Summary) && string.IsNullOrWhiteSpace(item.ExtractedText));
            if (missingText > 0)
            {
                output.AppendLine(CultureInfo.InvariantCulture, $"- {missingText} 条活动记录没有摘要或提取文本；这部分仅能依据已保存的应用、标题和时段。");
            }
        }

        foreach (var group in activity.GroupBy(item => (Hour: item.Timestamp.ToCapturedLocalTime().Hour, item.Timestamp.UtcOffsetMinutes)))
        {
            var items = group.ToArray();
            var examples = Representatives(items, samplesPerHour);
            var applications = items.GroupBy(item => item.AppName, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(app => app.Count()).ThenBy(app => app.Key, StringComparer.Ordinal).Take(3);
            output.AppendLine(CultureInfo.InvariantCulture,
                $"- {Label(items[0])}—{Label(items[^1])}：{items.Length} 条；{string.Join("、", applications.Select(app => MarkdownText(app.Key, 60)))}");
            foreach (var item in examples)
            {
                output.AppendLine(CultureInfo.InvariantCulture,
                    $"  - {Label(item)} {MarkdownText(item.AppName, 60)}：{MarkdownText(item.WindowTitle, 100)}（记录 `{MarkdownText(item.Id, 80)}`）");
            }
        }

        AppendControlMarkers(output, events);
    }

    // 控制记录逐条渲染会随采样频率线性膨胀：缺口标记按原因聚合成一行，暂停/恢复保留但设上限。
    private static void AppendControlMarkers(StringBuilder output, IReadOnlyList<ActivityEvent> events)
    {
        var control = events.Where(item => item.Source == SourceKind.SystemControl).ToArray();
        if (control.Length == 0)
        {
            return;
        }

        var pauses = control.Where(item => item.WindowTitle is "CapturePaused" or "CaptureResumed").ToArray();
        foreach (var item in pauses.Take(MaxPauseMarkerLines))
        {
            output.AppendLine(CultureInfo.InvariantCulture,
                $"- {Label(item)} **{(item.WindowTitle == "CapturePaused" ? "采集暂停" : "采集恢复")}**（记录 `{MarkdownText(item.Id, 80)}`）");
        }

        if (pauses.Length > MaxPauseMarkerLines)
        {
            output.AppendLine(CultureInfo.InvariantCulture,
                $"- 另有 {pauses.Length - MaxPauseMarkerLines} 条暂停/恢复记录未逐条列出。");
        }

        // 单个缺口标记已经聚合了同一原因同一日的多次失败，这里再按原因汇总，避免逐条输出。
        var gaps = control.Where(IsGapMarker)
            .Select(ToGapRow)
            .GroupBy(row => row.Reason, StringComparer.OrdinalIgnoreCase)
            .Select(group => new
            {
                Reason = group.Key,
                Count = group.Sum(row => row.Count),
                First = group.Min(row => row.FirstUtc),
                Last = group.Max(row => row.LastUtc),
                OffsetMinutes = group.Min(row => row.OffsetMinutes),
                Ids = group.OrderBy(row => row.FirstUtc).Take(MaxGapMarkerIds).Select(row => row.Id).ToArray()
            })
            .OrderByDescending(group => group.Count)
            .ThenBy(group => group.Reason, StringComparer.Ordinal)
            .ToArray();

        foreach (var gap in gaps.Take(MaxGapReasonLines))
        {
            var offset = TimeSpan.FromMinutes(gap.OffsetMinutes);
            var records = string.Join("、", gap.Ids.Select(id => $"`{MarkdownText(id, 80)}`"));
            output.AppendLine(CultureInfo.InvariantCulture,
                $"- 采集诊断（{MarkdownText(gap.Reason, 60)}）：影响样本 {gap.Count} 条，{FormatInstant(gap.First, offset)}—{FormatInstant(gap.Last, offset)}；记录 {records}");
        }

        if (gaps.Length > MaxGapReasonLines)
        {
            output.AppendLine(CultureInfo.InvariantCulture, $"- 另有 {gaps.Length - MaxGapReasonLines} 类采集诊断未列出。");
        }
    }

    private static GapRow ToGapRow(ActivityEvent item) => new(
        item.Metadata.GetValueOrDefault(CaptureGapMetadata.Reason) is { Length: > 0 } reason ? reason : "未知",
        ReadGapCount(item),
        item.Timestamp.OccurredAtUtc,
        ReadGapInstant(item) ?? item.Timestamp.OccurredAtUtc,
        item.Timestamp.UtcOffsetMinutes,
        item.Id);

    private static long ReadGapCount(ActivityEvent item) =>
        long.TryParse(item.Metadata.GetValueOrDefault(CaptureGapMetadata.Count), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out var count) && count > 0 ? count : 1;

    private static DateTimeOffset? ReadGapInstant(ActivityEvent item) =>
        DateTimeOffset.TryParse(item.Metadata.GetValueOrDefault(CaptureGapMetadata.LastUtc), CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out var last) ? last.ToUniversalTime() : null;

    private static string FormatInstant(DateTimeOffset utc, TimeSpan offset) =>
        utc.ToOffset(offset).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);

    // Redact values before JSON serialization so neither its syntax nor the evidence hash is altered.
    internal static (IReadOnlyDictionary<string, int> Counts, int Redactions) RedactAppCounts(
        ITextRedactor redactor, IReadOnlyDictionary<string, int> apps)
    {
        var totals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var redactions = 0;
        foreach (var app in apps)
        {
            var value = redactor.Redact(app.Key);
            totals[value.Text] = totals.GetValueOrDefault(value.Text) + app.Value;
            redactions += value.Count;
        }

        return (totals, redactions);
    }

    internal static string MarkdownText(string? value, int limit) => SingleLine(value, limit)
        .Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
        .Replace(">", "&gt;", StringComparison.Ordinal).Replace("[", "&#91;", StringComparison.Ordinal)
        .Replace("]", "&#93;", StringComparison.Ordinal).Replace("`", "'", StringComparison.Ordinal)
        .Replace("|", "\\|", StringComparison.Ordinal);

    // 缺口标记由 CaptureControlAuditWriter 写入 WindowTitle，元数据里只有原因/条数/时段。
    private static bool IsGapMarker(ActivityEvent item) =>
        string.Equals(item.WindowTitle, CaptureGapMetadata.Title, StringComparison.OrdinalIgnoreCase);
}

internal sealed record ReportInputBatch(ActivityEvent[] Events, string Text);

internal sealed record GapRow(string Reason, long Count, DateTimeOffset FirstUtc, DateTimeOffset LastUtc, int OffsetMinutes, string Id);
