using System.Globalization;
using System.Text;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using Microsoft.Extensions.Logging;

namespace AiAssistant.Summarization;

/// <summary>
/// Turns deterministic activity segments into short semantic timeline entries. This is the "map"
/// stage the timeline needs: hourly application names never answer "what did I actually do", and a
/// single whole-day call cannot describe how the day unfolded. Only the few heaviest segments are
/// summarised, so the call count stays bounded (3-6 small calls per daily report). Every failure is
/// non-fatal: the deterministic timeline remains complete without it.
/// </summary>
internal sealed class SegmentActivitySummarizer(
    IModelGateway model,
    ModelEndpointTier tier,
    int maxSegments,
    ILogger logger)
{
    /// <summary>
    /// Blocks shorter than this keep the deterministic slot row: summarising a single blip adds
    /// noise, and a 30-second segment must not displace an hour of real activity in the timeline.
    /// </summary>
    public static readonly TimeSpan MinimumSegmentDuration = TimeSpan.FromMinutes(3);

    private const int MaxPromptEvents = 20;
    private const int MaxEventTextLength = 120;

    private const string SystemPrompt = """
        你是本机个人活动记录的精炼器。根据给定的工作片段记录，用一句不超过 30 字的简体中文说明该时段实际完成的事情。
        只输出这一句：不要引号、编号、Markdown、解释或结尾寒暄；不要编造记录中没有的内容；
        不要输出密码、密钥、完整文件路径或个人信息。
        """;

    public async Task<IReadOnlyList<TimelineRow>> SummarizeAsync(
        IReadOnlyList<ActivitySegment> segments,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(segments);
        var limit = Math.Clamp(maxSegments, 0, 24);
        if (limit == 0 || segments.Count == 0 || !model.Capability.IsOperational)
        {
            return [];
        }

        // Heaviest segments first (highest information value), then back to chronological order for
        // the report. Selection is deterministic, so the same day always summarises the same blocks.
        var selected = segments
            .Where(segment => segment.Duration >= MinimumSegmentDuration)
            .OrderByDescending(segment => segment.Duration)
            .ThenBy(segment => segment.StartUtc)
            .Take(limit)
            .OrderBy(segment => segment.StartUtc)
            .ToArray();
        if (selected.Length == 0)
        {
            return [];
        }

        var rows = new List<TimelineRow>(selected.Length);
        foreach (var segment in selected)
        {
            ct.ThrowIfCancellationRequested();
            var summary = await SummarizeSegmentAsync(segment, ct);
            if (summary is null)
            {
                continue;
            }

            var row = ToRow(segment, summary);
            if (row is not null)
            {
                rows.Add(row);
            }
        }

        return rows;
    }

    private async Task<string?> SummarizeSegmentAsync(ActivitySegment segment, CancellationToken ct)
    {
        try
        {
            var response = await model.CompleteAsync(
                new ModelCompletionRequest(
                    SystemPrompt,
                    BuildPrompt(segment),
                    Tier: tier,
                    Purpose: "report-segment",
                    Temperature: 0.2,
                    MaxOutputTokens: 400),
                ct);
            var summary = ReportTimelineBuilder.TrimTrailingPunctuation(
                ReportTimelineBuilder.NormalizeText(response.Text) ?? string.Empty);
            return summary.Length == 0 ? null : summary;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogInformation(
                "Segment summary skipped for segment {SegmentIndex} with {ExceptionType}.",
                segment.Index,
                ex.GetType().Name);
            return null;
        }
    }

    private static string BuildPrompt(ActivitySegment segment)
    {
        var first = segment.Events[0].Timestamp;
        var offset = TimeSpan.FromMinutes(first.UtcOffsetMinutes);
        var start = segment.StartUtc.ToOffset(offset);
        var end = segment.EndUtc.ToOffset(offset);
        var minutes = Math.Max(1, (int)Math.Round(segment.Duration.TotalMinutes));

        var builder = new StringBuilder();
        builder.AppendLine(CultureInfo.InvariantCulture,
            $"片段：{start:HH:mm}-{end:HH:mm}（{minutes} 分钟）");
        builder.AppendLine(CultureInfo.InvariantCulture,
            $"应用：{string.Join("、", segment.AppCounts.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).Take(6).Select(pair => $"{pair.Key}={pair.Value}"))}");
        builder.AppendLine("记录：");
        foreach (var item in SelectPromptEvents(segment.Events))
        {
            var local = item.Timestamp.ToCapturedLocalTime();
            var text = ReportTimelineBuilder.NormalizeText(item.Summary)
                       ?? ReportTimelineBuilder.NormalizeText(item.ExtractedText)
                       ?? string.Empty;
            if (text.Length > MaxEventTextLength)
            {
                text = text[..MaxEventTextLength];
            }

            var line = $"- {local:HH:mm} [{item.AppName}] {ReportTimelineBuilder.NormalizeText(item.WindowTitle)} {text}";
            builder.AppendLine(line.TrimEnd());
        }

        return builder.ToString();
    }

    /// <summary>Evenly spread at most <see cref="MaxPromptEvents"/> records so a long block is not cut at its start.</summary>
    private static IReadOnlyList<ActivityEvent> SelectPromptEvents(IReadOnlyList<ActivityEvent> events)
    {
        if (events.Count <= MaxPromptEvents)
        {
            return events;
        }

        var picked = new ActivityEvent[MaxPromptEvents];
        var step = (double)events.Count / MaxPromptEvents;
        for (var i = 0; i < MaxPromptEvents; i++)
        {
            picked[i] = events[Math.Min(events.Count - 1, (int)(i * step))];
        }

        return picked;
    }

    private static TimelineRow? ToRow(ActivitySegment segment, string summary)
    {
        var first = segment.Events[0].Timestamp;
        var offset = TimeSpan.FromMinutes(first.UtcOffsetMinutes);
        var localStart = segment.StartUtc.ToOffset(offset);
        var localEnd = segment.EndUtc.ToOffset(offset);
        var date = DateOnly.FromDateTime(localStart.DateTime);
        var startMinute = Math.Clamp((localStart.Hour * 60) + localStart.Minute, 0, 1439);
        var endMinute = DateOnly.FromDateTime(localEnd.DateTime) == date
            ? Math.Clamp((localEnd.Hour * 60) + localEnd.Minute, 0, 1440)
            : 1440;
        if (endMinute <= startMinute)
        {
            endMinute = Math.Min(1440, startMinute + 1);
        }

        // Keep the concrete evidence next to the model's one-line summary; a summary alone cannot
        // tell the reader which document or application the block belongs to.
        var evidence = ReportTimelineBuilder.FormatEvidence(segment.AppCounts, segment.Events);
        var text = evidence.Length == 0 ? summary : $"{summary}（{evidence}）";
        return new TimelineRow(date, startMinute, endMinute, TimelineRowKind.Segment, text);
    }
}
