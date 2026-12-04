using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace AiAssistant.Desktop.Views.Tabs;

public sealed partial class DataExportTabView : TabViewBase
{
    public DataExportTabView()
    {
        InitializeComponent();
    }

    /// <summary>窄屏把「删除本地数据 | 导出与保留」改为上下堆叠，备份与保留卡片顺延。</summary>
    protected override void OnCompactChanged(bool compact)
    {
        SetCardGridShape(RootGrid, rows: compact ? 4 : 3, starRow: -1, twoColumns: !compact);

        if (compact)
        {
            var gap = new Thickness(0, 0, 0, 12);
            PlaceCard(CardDelete, 0, 0, 1, gap);
            PlaceCard(CardExport, 1, 0, 1, gap);
            PlaceCard(CardBackup, 2, 0, 1, gap);
            PlaceCard(CardRetention, 3, 0, 1, default);
            return;
        }

        PlaceCard(CardDelete, 0, 0, 1, new Thickness(0, 0, 8, 12));
        PlaceCard(CardExport, 0, 1, 1, new Thickness(8, 0, 0, 12));
        PlaceCard(CardBackup, 1, 0, 2, new Thickness(0, 0, 0, 12));
        PlaceCard(CardRetention, 2, 0, 2, default);
    }

    /// <summary>
    /// NumericUpDown 把键盘焦点交给模板内的 TextBox，而 AutomationProperties.Name 挂在容器上，
    /// 读屏会念成"编辑框"。模板应用后把名字同步到内部 TextBox。
    /// </summary>
    private void OnRetentionSpinnerLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is not NumericUpDown spinner)
        {
            return;
        }

        var name = AutomationProperties.GetName(spinner);
        var editor = spinner.GetVisualDescendants().OfType<TextBox>().FirstOrDefault();
        if (editor is not null && !string.IsNullOrWhiteSpace(name))
        {
            AutomationProperties.SetName(editor, name);
        }
    }

    private async void OnCopyBackupKeyClick(object? sender, RoutedEventArgs e)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null || string.IsNullOrEmpty(BackupKeyBox.Text))
        {
            return;
        }

        await clipboard.SetTextAsync(BackupKeyBox.Text);
    }
}
