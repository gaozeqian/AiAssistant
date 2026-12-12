namespace AiAssistant.Desktop.Views.Workspaces;

/// <summary>
/// Reports page shell: the two-column layout, the shared content header and the three content
/// views. Settings live in <see cref="ReportsGenerateView"/>; the bodies in
/// <see cref="ReportsDailyView"/>, <see cref="ReportsWeeklyView"/> and <see cref="ReportsRangeView"/>.
/// </summary>
public sealed partial class ReportsView : DesktopViewBase
{
    public ReportsView()
    {
        InitializeComponent();
    }

    /// <summary>Compact 时把设置列收窄，给报告正文留出阅读宽度。</summary>
    protected override void OnCompactChanged(bool compact) =>
        LayoutGrid.ColumnDefinitions[0].Width = SidebarWidth(compact);
}
