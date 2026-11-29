using AiAssistant.Application.Ports;

namespace AiAssistant.Desktop.ViewModels;

/// <summary>
/// 日报与周报共用的展示文案。两个面板对「证据完整度」和「模型摘要健康度」的措辞必须完全一致，
/// 否则同一份降级版本在日报里提示、在周报里沉默，用户会以为是数据问题。
/// </summary>
internal static class ReportPanelText
{
    public static string DescribePeriod(ReportEvidenceStamp? evidence) => evidence switch
    {
        { IsPreview: true } => "预览",
        { IsPreview: false } => "正式版",
        _ => "旧版 · 覆盖未核实"
    };

    public static string DescribeSummaryHealth(ReportVersionItem? item) =>
        item is null ? string.Empty : DescribeSummaryHealth(ReportSummaryStatus.FromDailyStats(item.Report.StatsJson));

    public static string DescribeSummaryHealth(ReportSummaryStatus? status)
    {
        if (status is null)
        {
            return string.Empty;
        }

        return status.State switch
        {
            "degraded" => status.RetryNotBeforeUtc is { } due
                ? $"模型摘要未生成：本版本仅含统计与时段证据，将于 {due.ToLocalTime():MM-dd HH:mm} 后自动重试。"
                : "模型摘要未生成：本版本仅含统计与时段证据，自动重试次数已用尽。",
            "no-evidence" => "本版本没有可提交给模型的活动证据，仅含统计口径说明。",
            _ => string.Empty
        };
    }
}
