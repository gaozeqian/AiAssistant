using AiAssistant.Application.Ports;
using AiAssistant.Application.UseCases;
using AiAssistant.Desktop.UiState;
using AiAssistant.Desktop.ViewModels;
using AiAssistant.Desktop.Views;
using AiAssistant.Testing.Common;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace AiAssistant.Desktop.Tests;

/// <summary>Workspace shell behavior: collapsible answer, sidebar auto-collapse and splitter widths.</summary>
[Trait("Category", "UI")]
public sealed partial class DesktopViewModelTests
{
    [Fact]
    public async Task Search_AnswerCanBeCopiedAndCollapsed()
    {
        var clock = new SystemClock();
        var search = new SearchViewModel(
            new EvidenceSearchUseCase(new FakeEvidenceSearch(CreateEvidence(clock)), new FakeAnswerer(), clock),
            TempArtifactDirectory.CreatePath("search-answer"));
        var copied = string.Empty;
        search.ClipboardWriter = text =>
        {
            copied = text;
            return Task.CompletedTask;
        };

        search.Query = "迁移";
        await search.AskCommand.ExecuteAsync(null);
        Assert.True(search.HasAnswer);

        await search.CopyAnswerCommand.ExecuteAsync(null);
        Assert.Equal(search.Answer, copied);
        Assert.Contains("已复制", search.StatusMessage, StringComparison.Ordinal);

        Assert.True(search.IsAnswerExpanded);
        search.ToggleAnswerCommand.Execute(null);
        Assert.False(search.IsAnswerExpanded);
        Assert.Equal("展开回答", search.AnswerToggleText);
        search.Dispose();
    }

    [Fact]
    public Task MainWindow_AutoCollapsesSidebarAndShowsSplitters() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateShell();
        var window = new MainWindow { DataContext = shell, Width = 1240, Height = 800 };
        window.Show();
        await shell.InitializeAsync();
        shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Timeline;
        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<GridSplitter>().Any());

        Assert.False(shell.IsSidebarCollapsed);
        window.Width = 900;
        await WaitUntilAsync(() => shell.IsSidebarCollapsed);
        window.Width = 1240;
        await WaitUntilAsync(() => !shell.IsSidebarCollapsed);
        window.Close();
    });

    [Fact]
    public Task MainWindow_SavesTheSplitterWidthWithUiState() => RunInHeadlessSession(async () =>
    {
        var store = new DesktopUiStateStore(TempArtifactDirectory.CreatePath("workspace-ui-state"));
        using var shell = CreateShell();
        var window = new MainWindow
        {
            DataContext = shell,
            Width = 1240,
            Height = 800,
            UiStateStore = store,
            InitialUiState = new DesktopUiState(),
        };
        window.Show();
        await shell.InitializeAsync();
        shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Timeline;
        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<Grid>().Any(grid => grid.Name == "LayoutGrid"));

        var grid = window.GetVisualDescendants().OfType<Grid>().Single(item => item.Name == "LayoutGrid");
        grid.ColumnDefinitions[0].Width = new GridLength(420);
        window.UpdateLayout();
        window.SaveUiState();

        var saved = store.Load().SplitterWidths;
        Assert.NotNull(saved);
        Assert.True(saved!.TryGetValue("timeline", out var width));
        Assert.InRange(width, 419, 421);
        window.Close();
    });
}
