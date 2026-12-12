using AiAssistant.Desktop.UiState;
using AiAssistant.Desktop.ViewModels;
using AiAssistant.Desktop.Views;
using AiAssistant.Testing.Common;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AiAssistant.Desktop.Tests;

/// <summary>Window geometry, remembered settings/diagnostics state and last-category routing.</summary>
[Trait("Category", "UI")]
public sealed partial class DesktopViewModelTests
{
    [Fact]
    public void UiState_RoundTripsChildWindowStateAndLastSelections()
    {
        var store = new DesktopUiStateStore(TempArtifactDirectory.CreatePath("window-state"));
        var state = new DesktopUiState(
            SettingsWindow: new WindowPlacement(120, 80, 820, 680, IsMaximized: true),
            DiagnosticsWindow: new WindowPlacement(200, 100, 980, 740),
            LastSettingsCategory: (int)SettingsCategory.Mcp,
            LastDiagnosticsTab: 3);

        store.Save(state);
        var loaded = store.Load();

        Assert.Equal(state.SettingsWindow, loaded.SettingsWindow);
        Assert.Equal(state.DiagnosticsWindow, loaded.DiagnosticsWindow);
        Assert.Equal((int)SettingsCategory.Mcp, loaded.LastSettingsCategory);
        Assert.Equal(3, loaded.LastDiagnosticsTab);
    }

    [Fact]
    public void Shell_OpenSettingsUsesTheLastCategory()
    {
        using var shell = CreateFullShell();
        shell.ShowSettings(SettingsCategory.Mcp);
        Assert.Equal(SettingsCategory.Mcp, shell.LastSettingsCategory);

        shell.SettingsWindow.SelectCategory(SettingsCategory.General);
        shell.OpenSettingsCommand.Execute(null);

        Assert.Equal(SettingsCategory.Mcp, shell.SettingsWindow.SelectedCategory?.Key);
    }

    [Fact]
    public Task WindowGeometryTracker_AppliesAndCapturesNormalBounds() => RunInHeadlessSession(async () =>
    {
        var window = new Window { Width = 500, Height = 400 };
        var tracker = new WindowGeometryTracker(window);
        tracker.Apply(new WindowPlacement(20, 20, 820, 680), 500, 400);
        Assert.Equal(820, window.Width, 1);
        Assert.Equal(680, window.Height, 1);

        window.Show();
        window.Width = 900;
        window.Height = 650;
        Dispatcher.UIThread.RunJobs();

        var captured = tracker.Capture();
        Assert.Equal(900, captured.Width, 1);
        Assert.Equal(650, captured.Height, 1);
        tracker.Dispose();
        window.Close();
        await Task.CompletedTask;
    });

    [Fact]
    public Task DiagnosticsWindow_RestoresTheSelectedTab() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateShell();
        await shell.InitializeAsync();
        var window = new DiagnosticsWindow
        {
            DataContext = shell.Diagnostics,
            SelectedTabIndex = 3,
        };
        window.Show();

        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<TextBlock>()
            .Any(block => block.Text == "最近脱敏结构化日志"));
        Assert.Equal(3, window.SelectedTabIndex);
        window.Close();
    });
}
