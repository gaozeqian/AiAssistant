using AiAssistant.Application.Ports;
using AiAssistant.Application.UseCases;
using AiAssistant.Core.Domain;
using AiAssistant.Desktop.Services;
using AiAssistant.Desktop.ViewModels;
using AiAssistant.Desktop.Views;
using AiAssistant.Desktop.Views.Settings;
using AiAssistant.Testing.Common;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AiAssistant.Desktop.Tests;

/// <summary>
/// Settings window behavior: ten categories, category search, dirty save/discard prompts, the
/// restart prompt and the five-tab diagnostics window.
/// </summary>
[Trait("Category", "UI")]
public sealed partial class DesktopViewModelTests
{
    [Fact]
    public void SettingsWindow_CategoriesAreOrderedByUseFrequency()
    {
        using var shell = CreateFullShell();

        Assert.Equal(
            new[]
            {
                SettingsCategory.General,
                SettingsCategory.Capture,
                SettingsCategory.Privacy,
                SettingsCategory.Voice,
                SettingsCategory.Reports,
                SettingsCategory.Model,
                SettingsCategory.Projects,
                SettingsCategory.Calendar,
                SettingsCategory.Mcp,
                SettingsCategory.Data,
            },
            shell.SettingsWindow.Categories.Select(category => category.Key).ToArray());
        Assert.All(shell.SettingsWindow.Categories, category =>
        {
            Assert.NotEmpty(category.Title);
            Assert.NotEmpty(category.Description);
        });
    }

    [Fact]
    public void SettingsWindow_SearchJumpsToTheOwningCategory()
    {
        using var shell = CreateFullShell();
        var viewModel = shell.SettingsWindow;

        viewModel.SearchText = "令牌";

        Assert.True(viewModel.IsSearching);
        Assert.Contains(viewModel.SearchResults, result => result.Category == SettingsCategory.Mcp);

        var hit = viewModel.SearchResults.First(result => result.Category == SettingsCategory.Mcp);
        viewModel.SelectedSearchResult = hit;

        Assert.Equal(SettingsCategory.Mcp, viewModel.SelectedCategory?.Key);
        Assert.False(viewModel.IsSearching);
        Assert.Empty(viewModel.SearchResults);
    }

    [Fact]
    public void SettingsWindow_SearchReflectsMovedModules()
    {
        using var shell = CreateFullShell();
        var viewModel = shell.SettingsWindow;

        viewModel.SearchText = "开机自启";
        Assert.Contains(viewModel.SearchResults, result => result.Category == SettingsCategory.General);

        viewModel.SearchText = "数据目录";
        Assert.Contains(viewModel.SearchResults, result => result.Category == SettingsCategory.Data);

        viewModel.SearchText = "应用分类覆盖";
        Assert.Contains(viewModel.SearchResults, result => result.Category == SettingsCategory.Projects);
    }

    [Fact]
    public Task SettingsWindow_GeneralCategoryShowsImmediateSettings() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateFullShell();
        var window = CreateSettingsWindow(shell, SettingsCategory.General);

        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<Button>()
            .Any(button => AutomationProperties.GetName(button) == "主题深色"));
        Assert.NotNull(ByAutomationName<CheckBox>(window, "启动时显示主窗口"));
        Assert.NotNull(ByAutomationName<ToggleSwitch>(window, "开机自启"));
        Assert.NotNull(ByAutomationName<Button>(window, "查看键盘快捷键"));
        Assert.NotNull(ByAutomationName<Button>(window, "重新打开首启向导"));

        window.GetVisualDescendants().OfType<Button>()
            .Single(button => AutomationProperties.GetName(button) == "主题深色")
            .Command!.Execute(null);
        Assert.Equal(ThemeChoice.Dark, shell.GeneralSettings.SelectedTheme);
        Assert.Equal(Avalonia.Styling.ThemeVariant.Dark, shell.ThemeVariant);

        window.Close();
    });

    [Fact]
    public void GeneralSettings_ShortcutHelpRequestsMainWindowActivation()
    {
        using var shell = CreateFullShell();
        var activations = 0;
        shell.MainWindowActivationRequested += () => activations++;

        shell.GeneralSettings.ShowShortcutsCommand.Execute(null);

        Assert.True(shell.IsShortcutHelpVisible);
        Assert.Equal(1, activations);

        // Closing the layer is not an activation request; only opening it needs the window shuffle.
        shell.CloseShortcutHelpCommand.Execute(null);
        Assert.False(shell.IsShortcutHelpVisible);
        Assert.Equal(1, activations);
    }

    [Fact]
    public Task SettingsWindow_PrivacyTogglesHaveVisibleLabels() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateFullShell();
        var window = CreateSettingsWindow(shell, SettingsCategory.Privacy);
        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<TextBlock>()
            .Any(block => block.Text == "自动隐藏敏感截图"));
        var labels = window.GetVisualDescendants().OfType<TextBlock>()
            .Select(block => block.Text)
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains("自动隐藏敏感截图", labels);
        Assert.Contains("会议转录", labels);
        Assert.Contains("浏览器标签页上报", labels);
        Assert.DoesNotContain("开机自启", labels);
        window.Close();
    });

    [Fact]
    public Task SettingsWindow_AutoStartLivesInGeneral() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateFullShell();
        var window = CreateSettingsWindow(shell, SettingsCategory.General);
        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<ToggleSwitch>()
            .Any(toggle => AutomationProperties.GetName(toggle) == "开机自启"));
        Assert.NotNull(ByAutomationName<ToggleSwitch>(window, "开机自启"));
        window.Close();
    });

    [Fact]
    public void SettingsWindow_ProjectDirtyStateTracksAndDiscardsDrafts()
    {
        var projects = new ProjectSettingsViewModel();
        projects.SelectedProject = new ProjectRow(
            new ProjectDefinition("project-1", "迁移计划", "数据库迁移", Archived: false));

        Assert.False(projects.HasUnsavedChanges);
        projects.ProjectName = "迁移计划（改名）";
        Assert.True(projects.HasProjectChanges);
        Assert.True(projects.HasUnsavedChanges);

        projects.DiscardChanges();

        Assert.False(projects.HasUnsavedChanges);
        Assert.Equal("迁移计划", projects.ProjectName);

        projects.NewProjectName = "新项目";
        Assert.True(projects.HasNewProjectChanges);
        Assert.True(projects.HasUnsavedChanges);
        projects.DiscardChanges();
        Assert.False(projects.HasUnsavedChanges);
        Assert.Equal(string.Empty, projects.NewProjectName);
    }

    [Fact]
    public void SettingsWindow_CalendarDirtyStateTracksTheSourceIdentity()
    {
        using var shell = CreateFullShell();
        var calendar = shell.Settings.Calendar;

        calendar.SelectedSource = CalendarSettingsViewModel.SourceOptions
            .Single(option => option.Kind == CalendarSourceKind.IcsFile);
        calendar.IcsPath = Path.Combine("fixtures", "team-calendar.ics");
        Assert.True(calendar.HasUnsavedChanges);

        calendar.DiscardChanges();
        Assert.False(calendar.HasUnsavedChanges);
        Assert.Equal(string.Empty, calendar.IcsPath);
    }

    [Fact]
    public Task SettingsWindow_SearchListNavigatesToTheOwningCategory() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateFullShell();
        var window = CreateSettingsWindow(shell, SettingsCategory.General);

        var searchBox = TextBoxByName(window, "搜索设置");
        searchBox.Text = "令牌";
        await WaitUntilAsync(() => shell.SettingsWindow.IsSearching);
        var results = window.GetVisualDescendants().OfType<ListBox>()
            .Single(list => list.Name == "SearchList");
        await WaitUntilAsync(() => results.ItemCount > 0);

        results.SelectedIndex = 0;
        await WaitUntilAsync(() => shell.SettingsWindow.SelectedCategory?.Key == SettingsCategory.Mcp);
        Assert.False(shell.SettingsWindow.IsSearching);
        window.Close();
    });

    [Fact]
    public Task SettingsWindow_SearchHitFocusesItsControl() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateFullShell();
        var window = CreateSettingsWindow(shell, SettingsCategory.General);
        var viewModel = shell.SettingsWindow;

        viewModel.SearchText = "令牌";
        await WaitUntilAsync(() => viewModel.SearchResults
            .Any(result => result.AnchorAutomationName == "本地 MCP 访问令牌"));

        viewModel.SelectedSearchResult = viewModel.SearchResults
            .First(result => result.AnchorAutomationName == "本地 MCP 访问令牌");
        await WaitUntilAsync(() =>
            window.FocusManager?.GetFocusedElement() is Control focused &&
            AutomationProperties.GetName(focused) == "本地 MCP 访问令牌");
        window.Close();
    });

    [Fact]
    public Task SettingsWindow_SearchExpandsFoldedReportRows() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateFullShell();
        var window = CreateSettingsWindow(shell, SettingsCategory.General);
        var viewModel = shell.SettingsWindow;

        viewModel.SearchText = "自动日报";
        await WaitUntilAsync(() => viewModel.SearchResults
            .Any(result => result.AnchorAutomationName == "自动日报设置"));
        viewModel.SelectedSearchResult = viewModel.SearchResults
            .First(result => result.AnchorAutomationName == "自动日报设置");

        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<Expander>()
            .Any(expander => AutomationProperties.GetName(expander) == "自动日报设置" && expander.IsExpanded));
        window.Close();
    });

    [Fact]
    public Task SettingsWindow_DirtyRailSwitchCanBeCancelled() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateShell();
        var window = CreateSettingsWindow(shell, SettingsCategory.Privacy);
        await shell.InitializeAsync();
        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<Views.Settings.PrivacySettingsView>().Any());

        shell.Capture.BlacklistText += $"{Environment.NewLine}私人银行网银";
        var dialogs = new FakeDialogService(false, false);
        window.DialogOverride = dialogs;

        var categoryList = CategoryList(window);
        categoryList.SelectedIndex = IndexOf(shell, SettingsCategory.Data);
        await WaitUntilAsync(() => dialogs.ConfirmCount == 2);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(SettingsCategory.Privacy, shell.SettingsWindow.SelectedCategory?.Key);
        Assert.True(shell.Capture.HasUnsavedChanges);
        var title = window.Title ?? string.Empty;
        Assert.True(title.StartsWith("设置 •", StringComparison.Ordinal), title);
        Assert.Equal(IndexOf(shell, SettingsCategory.Privacy), categoryList.SelectedIndex);

        await shell.Capture.InitializeAsync();
        window.Close();
    });

    [Fact]
    public Task SettingsWindow_DirtyRailSwitchCanDiscardEdits() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateShell();
        var window = CreateSettingsWindow(shell, SettingsCategory.Privacy);
        await shell.InitializeAsync();
        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<Views.Settings.PrivacySettingsView>().Any());

        shell.Capture.BlacklistText += $"{Environment.NewLine}私人银行网银";
        window.DialogOverride = new FakeDialogService(false, true);

        CategoryList(window).SelectedIndex = IndexOf(shell, SettingsCategory.Data);
        await WaitUntilAsync(() => shell.SettingsWindow.SelectedCategory?.Key == SettingsCategory.Data);

        Assert.False(shell.Capture.HasUnsavedChanges);
        Assert.DoesNotContain("私人银行网银", shell.Capture.BlacklistText, StringComparison.Ordinal);
        window.Close();
    });

    [Fact]
    public Task SettingsWindow_SaveThenRestartNowRequestsRelaunch() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateFullShell();
        var window = CreateSettingsWindow(shell, SettingsCategory.Capture);
        await shell.InitializeAsync();
        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<Views.Settings.CaptureSettingsView>().Any());

        shell.Capture.CaptureDirectoriesText = TempArtifactDirectory.CreatePath("settings-capture-scope");
        var dialogs = new FakeDialogService(true, true);
        window.DialogOverride = dialogs;

        var restarted = 0;
        shell.RestartRequested += () => restarted++;

        CategoryList(window).SelectedIndex = IndexOf(shell, SettingsCategory.Data);
        await WaitUntilAsync(() => shell.SettingsWindow.SelectedCategory?.Key == SettingsCategory.Data);

        Assert.False(shell.Capture.HasUnsavedChanges);
        Assert.Equal(2, dialogs.ConfirmCount);
        Assert.Contains("需要重启", dialogs.LastRequest!.Title, StringComparison.Ordinal);
        Assert.Equal(1, restarted);
        window.Close();
    });

    [Fact]
    public Task SettingsWindow_CaptureCadenceSaveDoesNotPromptRestart() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateFullShell();
        var window = CreateSettingsWindow(shell, SettingsCategory.Capture);
        await shell.InitializeAsync();
        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<Views.Settings.CaptureSettingsView>().Any());

        shell.Capture.CaptureIdleSeconds += 5;
        var dialogs = new FakeDialogService(true);
        window.DialogOverride = dialogs;

        var restarted = 0;
        shell.RestartRequested += () => restarted++;

        CategoryList(window).SelectedIndex = IndexOf(shell, SettingsCategory.Data);
        await WaitUntilAsync(() => shell.SettingsWindow.SelectedCategory?.Key == SettingsCategory.Data);

        Assert.False(shell.Capture.HasCapturePageChanges);
        Assert.Equal(1, dialogs.ConfirmCount);
        Assert.DoesNotContain("需要重启", dialogs.LastRequest!.Title, StringComparison.Ordinal);
        Assert.Equal(0, restarted);
        Assert.Contains("已保存", shell.Capture.CaptureSettingsStatusMessage, StringComparison.Ordinal);
        window.Close();
    });

    [Fact]
    public Task SettingsWindow_PrivacyBlacklistSaveDoesNotPromptRestart() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateFullShell();
        var window = CreateSettingsWindow(shell, SettingsCategory.Privacy);
        await shell.InitializeAsync();
        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<Views.Settings.PrivacySettingsView>().Any());

        shell.Capture.BlacklistText += $"{Environment.NewLine}私人银行网银";
        var dialogs = new FakeDialogService(true);
        window.DialogOverride = dialogs;

        var restarted = 0;
        shell.RestartRequested += () => restarted++;

        CategoryList(window).SelectedIndex = IndexOf(shell, SettingsCategory.Data);
        await WaitUntilAsync(() => shell.SettingsWindow.SelectedCategory?.Key == SettingsCategory.Data);

        Assert.False(shell.Capture.HasPrivacyChanges);
        Assert.Equal(1, dialogs.ConfirmCount);
        Assert.DoesNotContain("需要重启", dialogs.LastRequest!.Title, StringComparison.Ordinal);
        Assert.Equal(0, restarted);
        window.Close();
    });

    [Fact]
    public void SettingsWindow_CaptureAndPrivacyTrackDirtyStateSeparately()
    {
        using var shell = CreateFullShell();
        var capture = shell.SettingsWindow.Categories.Single(item => item.Key == SettingsCategory.Capture);
        var privacy = shell.SettingsWindow.Categories.Single(item => item.Key == SettingsCategory.Privacy);

        shell.Capture.BlacklistText += $"{Environment.NewLine}私人银行网银";

        Assert.True(shell.Capture.HasPrivacyChanges);
        Assert.False(shell.Capture.HasCapturePageChanges);
        Assert.True(privacy.HasUnsavedChanges);
        Assert.False(capture.HasUnsavedChanges);

        shell.Capture.DiscardPrivacyChanges();

        Assert.False(shell.Capture.HasUnsavedChanges);
        Assert.False(privacy.HasUnsavedChanges);
    }

    [Fact]
    public Task SettingsWindow_ClosePromptsWhenTheCurrentCategoryIsDirty() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateShell();
        var window = CreateSettingsWindow(shell, SettingsCategory.Privacy);
        await shell.InitializeAsync();
        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<Views.Settings.PrivacySettingsView>().Any());

        shell.Capture.BlacklistText += $"{Environment.NewLine}私人银行网银";
        var cancelling = new FakeDialogService(false, false);
        window.DialogOverride = cancelling;

        window.Close();
        await WaitUntilAsync(() => cancelling.ConfirmCount == 2);
        Assert.True(window.IsVisible);

        var discarding = new FakeDialogService(false, true);
        window.DialogOverride = discarding;
        window.Close();
        await WaitUntilAsync(() => !window.IsVisible);
        Assert.False(shell.Capture.HasUnsavedChanges);
    });

    [Fact]
    public Task SettingsWindow_SavesTheAutoReportScheduleBeforeSwitching() => RunInHeadlessSession(async () =>
    {
        using var voice = new VoiceControlViewModel(new FakeVoiceSession());
        var store = new RecordingScheduleSettingsStore(
            new ReportScheduleSettings(new TimeOnly(0, 30), Enabled: true));
        using var shell = CreateShellWithVoice(
            voice,
            new ReportScheduleSettingsUseCase(store));
        var window = CreateSettingsWindow(shell, SettingsCategory.Reports);
        await shell.InitializeAsync();

        shell.Reports.ScheduleTime = TimeSpan.FromHours(1);
        Assert.True(shell.Reports.HasUnsavedChanges);
        window.DialogOverride = new FakeDialogService(true);

        CategoryList(window).SelectedIndex = IndexOf(shell, SettingsCategory.General);
        await WaitUntilAsync(() => shell.SettingsWindow.SelectedCategory?.Key == SettingsCategory.General);

        Assert.False(shell.Reports.HasUnsavedChanges);
        Assert.Equal(TimeSpan.FromHours(1), store.Settings.DailyLocalTime.ToTimeSpan());
        window.Close();
    });

    [Fact]
    public Task Shell_QuitMessageMentionsUnsavedSettingsEdits() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateFullShell();
        shell.Capture.BlacklistText += $"{Environment.NewLine}私人银行网银";
        var dialogs = new FakeDialogService(confirm: false);
        shell.DialogService = dialogs;

        await shell.RequestQuitAsync();

        Assert.Contains("未保存", dialogs.LastRequest!.Message, StringComparison.Ordinal);
        Assert.False(shell.IsExitRequested);
    });

    [Fact]
    public Task SettingsWindow_CloseCoversDirtyCategoriesThatAreNotVisible() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateShell();
        var window = CreateSettingsWindow(shell, SettingsCategory.Privacy);
        await shell.InitializeAsync();
        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<Views.Settings.PrivacySettingsView>().Any());

        shell.Capture.BlacklistText += $"{Environment.NewLine}私人银行网银";
        // Programmatic deep links can move to another category without the rail's prompt.
        shell.SettingsWindow.SelectCategory(SettingsCategory.Data);
        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<Views.Settings.DataSettingsView>().Any());

        var dialogs = new FakeDialogService(false, true);
        window.DialogOverride = dialogs;
        window.Close();
        await WaitUntilAsync(() => !window.IsVisible);

        Assert.Equal(2, dialogs.ConfirmCount);
        Assert.Contains("隐私与证据", dialogs.Requests[0].Message, StringComparison.Ordinal);
        Assert.False(shell.Capture.HasUnsavedChanges);
    });

    [Fact]
    public Task DiagnosticsWindow_TabsHostTheFivePanels() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateShell();
        await shell.InitializeAsync();
        var window = CreateDiagnosticsWindow(shell);
        await WaitUntilAsync(() => window.GetVisualDescendants()
            .OfType<Views.Diagnostics.DiagnosticsView>().Any());

        var tabs = window.GetVisualDescendants().OfType<Views.Diagnostics.DiagnosticsView>().Single();
        string[] anchors =
        [
            "加密数据库",
            "平台能力",
            "最近后台任务",
            "最近脱敏结构化日志",
            "诊断导出（脱敏）",
        ];

        for (var index = 0; index < anchors.Length; index++)
        {
            tabs.SelectTab(index);
            Dispatcher.UIThread.RunJobs();
            var anchor = anchors[index];
            await WaitUntilAsync(() => window.GetVisualDescendants().OfType<TextBlock>()
                .Any(block => block.Text == anchor));
        }

        window.Close();
    });

    private static ListBox CategoryList(Window window) =>
        window.GetVisualDescendants().OfType<ListBox>().Single(list => list.Name == "CategoryList");

    private static int IndexOf(ShellViewModel shell, SettingsCategory category) =>
        shell.SettingsWindow.Categories
            .Select((item, index) => (item, index))
            .Single(pair => pair.item.Key == category).index;
}
