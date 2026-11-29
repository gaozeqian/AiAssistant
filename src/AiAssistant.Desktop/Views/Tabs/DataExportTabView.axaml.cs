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
        // async void 的异常不会回到调用方，会直接抛到 Dispatcher；剪贴板在 Wayland/X11
        // 或窗口销毁期间失败是常见情况，必须就地兜住，否则整个应用退出。
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null || string.IsNullOrEmpty(BackupKeyBox.Text))
            {
                return;
            }

            await clipboard.SetTextAsync(BackupKeyBox.Text);
        }
        catch (Exception ex)
        {
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                "Desktop.DataExportTabView.OnCopyBackupKeyClick",
                ex);
        }
    }
}
