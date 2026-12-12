using AiAssistant.Desktop.ViewModels;
using AiAssistant.Desktop.Views;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;

namespace AiAssistant.Desktop.Tests;

/// <summary>About surface, diagnostics summary copy and host routing for the about command.</summary>
[Trait("Category", "UI")]
public sealed partial class DesktopViewModelTests
{
    [Fact]
    public void Shell_AboutCommandIsRoutedToTheHost()
    {
        using var shell = CreateFullShell();
        var raised = 0;
        shell.AboutRequested += () => raised++;

        shell.OpenAboutCommand.Execute(null);

        Assert.Equal(1, raised);
    }

    [Fact]
    public async Task Diagnostics_SummaryCanBeCopiedWithoutActivityContent()
    {
        using var shell = CreateShell();
        await shell.InitializeAsync();
        var copied = string.Empty;
        shell.Diagnostics.ClipboardWriter = text =>
        {
            copied = text;
            return Task.CompletedTask;
        };

        await shell.Diagnostics.CopySummaryCommand.ExecuteAsync(null);

        Assert.Contains("时光诊断摘要", copied, StringComparison.Ordinal);
        Assert.Contains("数据库", copied, StringComparison.Ordinal);
        Assert.DoesNotContain("活动正文", copied, StringComparison.Ordinal);
        Assert.Contains("已复制", shell.Diagnostics.SummaryCopyStatusText, StringComparison.Ordinal);
    }

    [Fact]
    public Task AboutDialog_ShowsVersionDataDirectoryAndLicense() => RunInHeadlessSession(async () =>
    {
        var about = new AboutViewModel(
            "v0.1.13",
            Path.Combine("data", "时光"),
            "Windows · 数据库健康",
            hasLicense: true,
            new RelayCommand(() => { }),
            new RelayCommand(() => { }),
            new RelayCommand(() => { }));
        var window = new AboutDialogWindow { DataContext = about };
        window.Show();

        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<TextBlock>()
            .Any(block => block.Text == "v0.1.13"));
        Assert.True(ByAutomationName<Button>(window, "打开许可与第三方组件")!.IsEnabled);
        Assert.True(ByAutomationName<TextBox>(window, "关于窗口数据目录")!.IsReadOnly);
        window.Close();
    });
}
