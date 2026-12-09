using Avalonia.Controls;

namespace AiAssistant.Desktop.Views.Tabs;

public sealed partial class MeetingsTabView : TabViewBase
{
    public MeetingsTabView()
    {
        InitializeComponent();
    }

    /// <summary>Compact 时把左侧列表收窄，给摘要与转录留出阅读宽度。</summary>
    protected override void OnCompactChanged(bool compact) =>
        LayoutGrid.ColumnDefinitions[0].Width = SidebarWidth(compact);
}
