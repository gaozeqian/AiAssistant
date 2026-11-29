using System.Globalization;
using System.Text;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;

namespace AiAssistant.Summarization;

/// <summary>Report-only, bounded textual evidence. Statistics never use these samples.</summary>
internal static class ReportCoverage
{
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
    internal static ReportInputBatch[] BuildBatches(IEnumerable<ActivityEvent> events)
    {
        const int batchBudget = 7_000;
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

    internal static ReportInputCoverage Measure(IReadOnlyList<ActivityEvent> events, int submitted, int summarized, int failed)
    {
        var activity = events.Where(item => item.Source != SourceKind.SystemControl).ToArray();
        return new ReportInputCoverage(activity.Length, submitted, summarized,
            activity.Count(item => string.IsNullOrWhiteSpace(item.Summary) && string.IsNullOrWhiteSpace(item.ExtractedText)),
            activity.Count(item => item.WindowTitle.Length > 120 ||
                (string.IsNullOrWhiteSpace(item.Summary) ? item.ExtractedText?.Length : item.Summary.Length) > 230), failed);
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
            $"- 活动证据 {coverage.EvidenceEvents} 条；提交模型 {coverage.SubmittedEvents} 条，获得批次摘要 {coverage.SummarizedEvents} 条；无正文 {coverage.WithoutText} 条、来源标题/正文超出单条预算 {coverage.TruncatedText} 条、摘要失败批次 {coverage.FailedBatches} 个。批次成功不代表每条记录都出现在叙述里。");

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

        foreach (var item in events.Where(item => item.Source == SourceKind.SystemControl &&
                     (item.WindowTitle is "CapturePaused" or "CaptureResumed" ||
                      item.Metadata.TryGetValue(CaptureGapMetadata.Title, out var title) && IsGapMarker(title))))
        {
            var label = item.WindowTitle switch
            {
                "CapturePaused" => "采集暂停",
                "CaptureResumed" => "采集恢复",
                _ => DescribeGap(item)
            };
            output.AppendLine(CultureInfo.InvariantCulture,
                $"- {Label(item)} **{label}**（记录 `{MarkdownText(item.Id, 80)}`）");
        }
    }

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

    private static bool IsGapMarker(string title) =>
        string.Equals(title, CaptureGapMetadata.Title, StringComparison.OrdinalIgnoreCase);

    private static string DescribeGap(ActivityEvent item)
    {
        var reason = item.Metadata.GetValueOrDefault(CaptureGapMetadata.Reason) ?? "未知";
        var count = item.Metadata.GetValueOrDefault(CaptureGapMetadata.Count) ?? "?";
        var first = item.Metadata.GetValueOrDefault(CaptureGapMetadata.FirstUtc);
        var last = item.Metadata.GetValueOrDefault(CaptureGapMetadata.LastUtc);
        var range = first is not null && last is not null
            ? $"{Label(item)}（{MarkdownText(first, 40)} 至 {MarkdownText(last, 40)}）"
            : Label(item);
        return $"采集诊断：{MarkdownText(reason, 60)}，影响样本 {MarkdownText(count, 16)} 条；时段 {range}";
    }
}

internal sealed record ReportInputBatch(ActivityEvent[] Events, string Text);
