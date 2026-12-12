using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;

namespace AiAssistant.Desktop.Views.Settings;

public sealed partial class DataSettingsView : DesktopViewBase
{
    public DataSettingsView()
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
