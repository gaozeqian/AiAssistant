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
                     item.WindowTitle is "CapturePaused" or "CaptureResumed"))
        {
            output.AppendLine(CultureInfo.InvariantCulture,
                $"- {Label(item)} **{(item.WindowTitle == "CapturePaused" ? "采集暂停" : "采集恢复")}**（记录 `{MarkdownText(item.Id, 80)}`）");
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
}
