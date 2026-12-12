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
