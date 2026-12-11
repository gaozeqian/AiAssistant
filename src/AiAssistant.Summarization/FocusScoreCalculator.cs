using System.Globalization;
using AiAssistant.Application.Ports;

namespace AiAssistant.Summarization;

/// <summary>
/// Heuristic focus score from the existing deterministic digest: deep-work share, context-switch
/// rate and the longest deep-work block. No model, no extra capture, no blocking.
/// </summary>
public static class FocusScoreCalculator
{
    public static FocusScore Compute(ActivityDigest digest, AppCategoryCatalog categories)
    {
        ArgumentNullException.ThrowIfNull(digest);
        ArgumentNullException.ThrowIfNull(categories);

        var activeMinutes = digest.ActiveMinutesByDay.Values.Sum();
        if (activeMinutes < 30)
        {
            return FocusScore.Insufficient;
        }

        var longestDeep = digest.LongestBlocksByApp.Values
            .Where(block => AppCategoryCatalog.IsDeepWork(categories.Resolve(block.AppName)))
            .OrderByDescending(block => block.Minutes)
            .ThenBy(block => block.AppName, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        var deepMinutes = longestDeep?.Minutes ?? 0;
        var hours = Math.Max(0.5, activeMinutes / 60d);
        var switchesPerHour = digest.ContextSwitchCount / hours;
        var score = (int)Math.Round(
            50 * Math.Clamp(deepMinutes / (double)activeMinutes, 0, 1) +
            30 * (1 - Math.Clamp(switchesPerHour / 20d, 0, 1)) +
            20 * Math.Clamp(deepMinutes / 90d, 0, 1));
        score = Math.Clamp(score, 0, 100);
        var level = score switch
        {
            >= 75 => "专注稳定",
            >= 55 => "中等",
            _ => "碎片化"
        };
        var switchRate = switchesPerHour.ToString("F1", CultureInfo.InvariantCulture);
        var summary =
            $"专注度 {score}/100（{level}）· 最长深度工作块 {deepMinutes} 分钟 · " +
            $"上下文切换 {digest.ContextSwitchCount} 次（约 {switchRate} 次/小时）。";

        var recommendations = new List<FocusRecommendation>(3);
        if (digest.HourlyActivity.Count > 0)
        {
            var peak = digest.HourlyActivity
                .OrderByDescending(item => item.EventCount)
                .ThenBy(item => item.Weekday)
                .ThenBy(item => item.Hour)
                .First();
            var peakHour = peak.Hour.ToString("00", CultureInfo.InvariantCulture);
            recommendations.Add(new FocusRecommendation(
                "保护高峰时段",
                $"最活跃时段是周{WeekdayLabel(peak.Weekday)} {peakHour}:00，建议把深度任务放在这里。",
                peak.EvidenceDate,
                EvidenceCount: peak.EventCount));
        }

        if (digest.AppTransitions.Count > 0)
        {
            var top = digest.AppTransitions[0];
            recommendations.Add(new FocusRecommendation(
                "减少最大切换",
                $"{top.FromApp} → {top.ToApp} 共 {top.Count} 次，是本期最大的上下文切换；可合并同类任务或延后消息处理。",
                top.EvidenceDate,
                top.ToApp,
                EvidenceCount: top.Count));
        }

        if (longestDeep is { Minutes: >= 60 })
        {
            recommendations.Add(new FocusRecommendation(
                "长块后安排休息",
                $"最长深度工作块 {longestDeep.Minutes} 分钟（{longestDeep.AppName}），建议在结束后留 5–10 分钟恢复。",
                longestDeep.Date,
                longestDeep.AppName,
                EvidenceCount: longestDeep.Minutes));
        }

        return new FocusScore(score, level, summary, recommendations);
    }

    private static string WeekdayLabel(DayOfWeek day) => day switch
    {
        DayOfWeek.Monday => "一",
        DayOfWeek.Tuesday => "二",
        DayOfWeek.Wednesday => "三",
        DayOfWeek.Thursday => "四",
        DayOfWeek.Friday => "五",
        DayOfWeek.Saturday => "六",
        _ => "日"
    };
}
