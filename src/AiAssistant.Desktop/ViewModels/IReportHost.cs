using AiAssistant.Application.Ports;

namespace AiAssistant.Desktop.ViewModels;

/// <summary>
/// 日报/周报面板与宿主之间的契约。面板只负责自己那条链路的状态与命令；跨面板共享的东西
/// （忙碌聚合、错误行、视图切换、导出目录、保存对话框、当前日期）由宿主提供。
/// 把这条边界固定下来之后，两个面板都可以脱离整个 ReportsViewModel 单独构造与验证。
/// </summary>
internal interface IReportHost
{
    /// <summary>唯一时间源（ADR-0009）；面板不得直接读系统时钟。</summary>
    IClock Clock { get; }

    /// <summary>当前选中日期；为空时面板不发起读写。</summary>
    DateOnly? ReportDate { get; }

    string ExportDirectory { get; }

    /// <summary>保存对话框由外壳在窗口就绪后注入；为空时回退到导出目录。</summary>
    ISaveFilePicker? SaveFilePicker { get; }

    /// <summary>数据清除期间两个面板都要冻结选中项与导出。</summary>
    bool IsPurging { get; }

    /// <summary>聚合后的忙碌状态：任一面板在刷新或生成时为真。生成入口用它做互斥。</summary>
    bool IsBusy { get; }

    /// <summary>换日/删除会自增；面板用它丢弃迟到的读写结果。</summary>
    int ViewRevision { get; }

    void ClearError();

    void ReportError(string message);

    void ReportDailyStatus(string message);

    void ReportWeeklyStatus(string message);

    /// <summary>面板的刷新/生成状态变化后通知宿主重算聚合的 <c>IsBusy</c>。</summary>
    void NotifyBusyChanged();

    /// <summary>周报生成成功后自动切到周报视图（与旧行为一致）。</summary>
    void RequestWeeklyView();
}
