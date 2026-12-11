using System.Text;
using AiAssistant.Application.Ports;

namespace AiAssistant.Application.UseCases;

/// <summary>
/// Applies the built-in report template and section toggles to the canonical Markdown stored with
/// a report version. The persisted Markdown is never rewritten; this is a display/export view.
/// </summary>
public static class ReportPresentationRenderer
{
    public static string Render(
        string markdown,
        ReportTemplateKind template,
        bool includeSummary,
        bool includeTimeline,
        bool includeStats,
        bool includeStandup,
        IReadOnlyList<DailyActivityStat>? dailyStats = null,
        ReportAudience audience = ReportAudience.PersonalReview)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return markdown;
        }

        // The standup view is internal by design; team/client audiences fall through to normal
        // section filtering so the standup never leaks.
        if (template == ReportTemplateKind.Standup && audience == ReportAudience.PersonalReview)
        {
            return RenderStandup(markdown, dailyStats);
        }

        if (audience == ReportAudience.PersonalReview &&
            includeSummary && includeTimeline && includeStats && includeStandup)
        {
            return markdown;
        }

        var document = Split(markdown);
        var builder = new StringBuilder(document.Title);
        foreach (var section in document.Sections)
        {
            var kind = Classify(section.Heading);
            if (!KeepForAudience(kind, audience))
            {
                continue;
            }

            var keep = kind switch
            {
                SectionKind.Overview or SectionKind.Highlights or SectionKind.Projects or SectionKind.Insights
                    => includeSummary,
                SectionKind.Timeline => includeTimeline,
                SectionKind.Stats => includeStats,
                SectionKind.Standup => includeStandup,
                _ => true
            };
            if (!keep)
            {
                continue;
            }

            builder.AppendLine();
            builder.AppendLine();
            builder.Append(section.Text);
        }

        return builder.ToString().TrimEnd() + "\n";
    }

    /// <summary>
    /// Audience filtering is a presentation decision, not a model rewrite. It deliberately keeps
    /// the canonical Markdown and its [E#] references intact.
    /// </summary>
    private static bool KeepForAudience(SectionKind kind, ReportAudience audience) => audience switch
    {
        ReportAudience.TeamUpdate => kind is not (
            SectionKind.Timeline or SectionKind.Stats or SectionKind.Standup or SectionKind.Evidence),
        ReportAudience.ClientProgress => kind is not (
            SectionKind.Highlights or SectionKind.Timeline or SectionKind.Stats or
            SectionKind.Standup or SectionKind.Evidence),
        _ => true
    };

    private static string RenderStandup(
        string markdown,
        IReadOnlyList<DailyActivityStat>? dailyStats)
    {
        var document = Split(markdown);
        var standup = document.Sections.FirstOrDefault(section =>
            section.Heading.Contains("站会", StringComparison.Ordinal));
        if (standup is not null)
        {
            return document.Title.TrimEnd() + "\n\n" + standup.Text.TrimEnd() + "\n";
        }

        if (dailyStats is { Count: > 0 })
        {
            // Range/weekly Markdown has no standup section. Build an honest draft from the
            // deterministic daily stats; "today" and blockers still need the user's input.
            var last = dailyStats[^1];
            var totalEvents = dailyStats.Sum(day => day.EventCount);
            var totalMinutes = dailyStats.Sum(day => day.ActiveMinutes);
            var apps = string.Join("、", last.AppCounts.OrderByDescending(pair => pair.Value).Take(3).Select(pair => pair.Key));
            return document.Title.TrimEnd() + "\n\n## 站会视图\n\n" +
                   $"- **昨天完成**：{last.Date:yyyy-MM-dd} 记录 {last.EventCount} 条活动，活跃 {last.ActiveMinutes} 分钟" +
                   (string.IsNullOrEmpty(apps) ? "。" : $"；主要应用：{apps}。") + "\n" +
                   $"- **今天计划**：请补充（区间共 {totalEvents} 条活动，累计活跃 {totalMinutes} 分钟）。\n" +
                   "- **阻塞项**：无记录。\n";
        }

        return document.Title.TrimEnd() +
               "\n\n## 站会视图\n\n该版本没有站会内容。\n";
    }

    private static MarkdownDocument Split(string markdown)
    {
        var normalized = markdown.Replace("\r\n", "\n", StringComparison.Ordinal);
        var lines = normalized.Split('\n');
        var titleLines = new List<string>();
        var sections = new List<MarkdownSection>();
        var currentHeading = string.Empty;
        var currentLines = new List<string>();

        foreach (var line in lines)
        {
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                if (currentLines.Count > 0)
                {
                    sections.Add(new MarkdownSection(currentHeading, string.Join("\n", currentLines).TrimEnd()));
                }

                currentHeading = line[3..].Trim();
                currentLines = [line];
            }
            else if (currentHeading.Length == 0)
            {
                titleLines.Add(line);
            }
            else
            {
                currentLines.Add(line);
            }
        }

        if (currentLines.Count > 0)
        {
            sections.Add(new MarkdownSection(currentHeading, string.Join("\n", currentLines).TrimEnd()));
        }

        return new MarkdownDocument(string.Join("\n", titleLines).TrimEnd(), sections);
    }

    private static SectionKind Classify(string heading)
    {
        if (heading.Contains("站会", StringComparison.Ordinal))
        {
            return SectionKind.Standup;
        }

        if (heading.Contains("时间线", StringComparison.Ordinal))
        {
            return SectionKind.Timeline;
        }

        if (heading.Contains("统计", StringComparison.Ordinal) ||
            heading.Contains("应用分布", StringComparison.Ordinal) ||
            heading.Contains("应用分类", StringComparison.Ordinal))
        {
            return SectionKind.Stats;
        }

        if (heading.Contains("证据", StringComparison.Ordinal))
        {
            return SectionKind.Evidence;
        }

        if (heading.Contains("关键成果", StringComparison.Ordinal))
        {
            return SectionKind.Highlights;
        }

        if (heading.Contains("项目进展", StringComparison.Ordinal))
        {
            return SectionKind.Projects;
        }

        if (heading.Contains("洞察", StringComparison.Ordinal))
        {
            return SectionKind.Insights;
        }

        if (heading.Contains("概览", StringComparison.Ordinal) ||
            heading.Contains("总结", StringComparison.Ordinal))
        {
            return SectionKind.Overview;
        }

        return SectionKind.Other;
    }

    private enum SectionKind
    {
        Other,
        Overview,
        Highlights,
        Projects,
        Insights,
        Timeline,
        Stats,
        Standup,
        Evidence
    }

    private sealed record MarkdownSection(string Heading, string Text);

    private sealed record MarkdownDocument(string Title, IReadOnlyList<MarkdownSection> Sections);
}
