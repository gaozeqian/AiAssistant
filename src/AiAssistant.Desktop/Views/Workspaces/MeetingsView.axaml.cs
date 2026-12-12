using Avalonia.Controls;

namespace AiAssistant.Desktop.Views.Workspaces;

public sealed partial class MeetingsView : DesktopViewBase
{
    public MeetingsView()
    {
        InitializeComponent();
    }

    /// <summary>Compact 时把左侧列表收窄，给摘要与转录留出阅读宽度。</summary>
    protected override void OnCompactChanged(bool compact) =>
        LayoutGrid.ColumnDefinitions[0].Width = SidebarWidth(compact);
}
