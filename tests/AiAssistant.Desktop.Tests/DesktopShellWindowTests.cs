using System.Runtime.CompilerServices;
using AiAssistant.Application.Policies;
using AiAssistant.Application.Ports;
using AiAssistant.Application.UseCases;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using AiAssistant.Desktop.Dialogs;
using AiAssistant.Desktop.UiState;
using AiAssistant.Desktop.ViewModels;
using AiAssistant.Desktop.Views;
using AiAssistant.Testing.Common;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AiAssistant.Desktop.Tests;

[Trait("Category", "UI")]
public sealed partial class DesktopViewModelTests
{
    [Fact]
    public Task MainWindow_XamlLoadsInHeadlessSession() => RunInHeadlessSession(() =>
    {
        var window = new MainWindow();
        window.Show();
        Assert.Equal("时光 · AI 个人活动追踪助手", window.Title);
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task MainWindow_ShowsProductVersionInHeader() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateShell();
        var window = new MainWindow { DataContext = shell };
        window.Show();
        await shell.InitializeAsync();

        var version = window.GetVisualDescendants()
            .OfType<TextBlock>()
            .Single(block => AutomationProperties.GetName(block) == "应用版本");
        Assert.Equal(shell.VersionText, version.Text);
        Assert.Matches(@"^v\d+\.\d+\.\d+", shell.VersionText);
        window.Close();
    });

    [Fact]
    public Task MainWindow_ShowsDataBoundaryOnceInStatusBar() => RunInHeadlessSession(() =>
    {
        var window = new MainWindow();
        window.Show();

        var blocks = window.GetVisualDescendants().OfType<TextBlock>().ToList();
        Assert.DoesNotContain(blocks, block => block.Text == "数据仅保存在本机");
        Assert.Single(blocks, block => AutomationProperties.GetName(block) == "数据边界状态");
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task MainWindow_CloseWithTrayHidesAndKeepsRunning() => RunInHeadlessSession(() =>
    {
        using var shell = CreateShell();
        var shutdownRequested = false;
        var window = new MainWindow
        {
            DataContext = shell,
            TrayAvailable = true,
            ShutdownRequested = () => shutdownRequested = true
        };
        window.Show();

        window.Close();

        Assert.False(shutdownRequested);
        Assert.False(shell.IsExitRequested);
        Assert.False(window.IsVisible);
        shell.IsExitRequested = true;
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task MainWindow_CloseWithoutTrayRequestsShutdown() => RunInHeadlessSession(() =>
    {
        using var shell = CreateShell();
        var shutdownRequested = false;
        var window = new MainWindow
        {
            DataContext = shell,
            TrayAvailable = false,
            ShutdownRequested = () => shutdownRequested = true
        };
        window.Show();

        window.Close();

        Assert.True(shutdownRequested);
        Assert.True(shell.IsExitRequested);
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task MainWindow_ExposesWorkspaceNavigationAndAccelerators() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateShell();
        var window = new MainWindow { DataContext = shell };
        window.Show();
        await shell.InitializeAsync();
        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<ListBoxItem>().Count() == 4);

        var items = window.GetVisualDescendants().OfType<ListBoxItem>().ToArray();
        Assert.Equal(4, items.Length);
        Assert.Equal(
            new[] { "时间线", "检索与问答", "日报与周报", "会议" },
            items.Select(item => AutomationProperties.GetName(item)).ToArray());
        Assert.Equal(
            new[] { "Ctrl+1", "Ctrl+2", "Ctrl+3", "Ctrl+4" },
            items.Select(item => AutomationProperties.GetAcceleratorKey(item)).ToArray());

        var navigation = window.GetVisualDescendants().OfType<ListBox>()
            .Single(list => AutomationProperties.GetName(list) == "主导航");
        Assert.Equal(4, navigation.ItemCount);
        window.Close();
    });

    [Fact]
    public Task MainWindow_PrimaryControlsExposeAutomationNames() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateFullShell();
        var window = new MainWindow { DataContext = shell };
        window.Show();
        await shell.InitializeAsync();
        await WaitUntilAsync(() => Names(window).Contains("搜索应用、标题或正文"));

        Assert.Contains("搜索应用、标题或正文", Names(window));
        Assert.Contains("刷新时间线", Names(window));

        shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Search;
        await WaitUntilAsync(() => Names(window).Contains("基于证据提问"));
        Assert.Contains("检索关键词或问题", Names(window));
        Assert.Contains("检索证据", Names(window));
        Assert.Contains("基于证据提问", Names(window));

        var settings = CreateSettingsWindow(shell, SettingsCategory.Voice);
        await WaitUntilAsync(() => Names(settings).Contains("记录命令音频"));
        Assert.Contains("记录命令音频", Names(settings));
        settings.Close();

        var diagnostics = CreateDiagnosticsWindow(shell);
        await WaitUntilAsync(() => Names(diagnostics).Contains("重新检查平台能力"));
        Assert.Contains("重新检查平台能力", Names(diagnostics));
        diagnostics.Close();
        window.Close();
    });

    [Fact]
    public Task Window_KeyboardShortcutsSwitchWorkspaces() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateShell();
        var window = new MainWindow { DataContext = shell };
        window.Show();
        await shell.InitializeAsync();
        window.Activate();

        Assert.Equal((int)WorkspaceKind.Timeline, shell.SelectedWorkspaceIndex);
        window.KeyPress(Key.D2, RawInputModifiers.Control, PhysicalKey.Digit2, "2");
        await WaitUntilAsync(() => shell.SelectedWorkspaceIndex == (int)WorkspaceKind.Search);
        Assert.Equal((int)WorkspaceKind.Search, shell.SelectedWorkspaceIndex);

        window.KeyPress(Key.D3, RawInputModifiers.Control, PhysicalKey.Digit3, "3");
        await WaitUntilAsync(() => shell.SelectedWorkspaceIndex == (int)WorkspaceKind.Reports);
        Assert.Equal((int)WorkspaceKind.Reports, shell.SelectedWorkspaceIndex);

        window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
        await WaitUntilAsync(() => shell.SelectedWorkspaceIndex == (int)WorkspaceKind.Search);
        Assert.Equal((int)WorkspaceKind.Search, shell.SelectedWorkspaceIndex);
        window.Close();
    });

    private static HashSet<string> Names(Window window) =>
        window.GetVisualDescendants()
            .OfType<Control>()
            .Select(control => AutomationProperties.GetName(control))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .ToHashSet(StringComparer.Ordinal);

    [Fact]
    public Task MainWindow_CloseHidesAndCanRestoreFromTray() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateShell();
        var window = new MainWindow { DataContext = shell };
        window.Show();
        await shell.InitializeAsync();

        window.Close();
        Assert.False(window.IsVisible);
        Assert.False(shell.IsExitRequested);

        window.ShowFromTray();
        Assert.True(window.IsVisible);
        shell.IsExitRequested = true;
        window.Close();
    });


    [Fact]
    public Task Shell_WorkspaceShortcutsSwitchAndRejectOutOfRange() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateShell(out _);
        await shell.InitializeAsync();

        shell.SelectWorkspaceCommand.Execute("2");
        Assert.Equal((int)WorkspaceKind.Reports, shell.SelectedWorkspaceIndex);

        shell.SelectWorkspaceCommand.Execute("0");
        Assert.Equal((int)WorkspaceKind.Timeline, shell.SelectedWorkspaceIndex);

        shell.SelectWorkspaceCommand.Execute("9");
        Assert.Equal((int)WorkspaceKind.Timeline, shell.SelectedWorkspaceIndex);

        await shell.RefreshCurrentCommand.ExecuteAsync(null);
    });


    [Fact]
    public Task ReportAndDataViewModels_SeedLocalTodayWithoutTimezoneCrash() => RunInHeadlessSession(async () =>
    {
        // Regression for a release-blocking bug: both view models used to seed their date with
        // `new DateTimeOffset(DateTime.Today, TimeSpan.Zero)`, which throws on any non-UTC machine
        // (DateTime.Today is Kind=Local; offset Zero only matches UTC). The exception aborted the
        // entire desktop shell, so the app showed no window and no tray on e.g. GMT+8 machines.
        var clock = new SystemClock();
        var reports = new ReportsViewModel(
            new ReportUseCase(new FakeReportJobQueue(), new FakeReportRepository(), clock),
            TempArtifactDirectory.CreatePath("reports-tz"));
        var data = new DataManagementViewModel(new FakeDataDeletionService());

        Assert.NotNull(reports.SelectedDate);
        Assert.NotNull(data.SelectedDate);
        Assert.Equal(DateTimeOffset.Now.Date, reports.SelectedDate!.Value);
        Assert.Equal(DateTimeOffset.Now.Date, data.SelectedDate!.Value);
        await Task.CompletedTask;
    });

    private static ShellViewModel CreateShell() => CreateShell(out _);

    private static SettingsWindow CreateSettingsWindow(
        ShellViewModel shell,
        SettingsCategory category,
        double width = 760,
        double height = 640)
    {
        Assert.NotNull(shell.SettingsWindow);
        shell.SettingsWindow.SelectCategory(category);
        var window = new SettingsWindow
        {
            DataContext = shell.SettingsWindow,
            Width = width,
            Height = height
        };
        window.Show();
        return window;
    }

    private static DiagnosticsWindow CreateDiagnosticsWindow(
        ShellViewModel shell,
        double width = 960,
        double height = 720)
    {
        var window = new DiagnosticsWindow
        {
            DataContext = shell.Diagnostics,
            Width = width,
            Height = height
        };
        window.Show();
        return window;
    }

    private static ShellViewModel CreateShell(MeetingsViewModel? meetings) => CreateShell(out _, meetings);

    private static ShellViewModel CreateShell(out DataManagementViewModel data, MeetingsViewModel? meetings = null)
    {
        var repository = new InMemoryEventRepository();
        var mediaStore = new FakeMediaStore();
        var clock = new SystemClock();
        var coordinator = new FakeCaptureCoordinator();
        var diagnostics = new DiagnosticsUseCase(
            new FakeCapabilityProvider(),
            new FakeMaintenanceService(),
            coordinator,
            new FakeReportJobQueue());
        data = new DataManagementViewModel(new FakeDataDeletionService());
        return new ShellViewModel(
            new TimelineViewModel(new TimelineUseCase(repository, mediaStore, clock)),
            new CaptureControlViewModel(
                new CaptureControlUseCase(coordinator, new FakeAutoStartService()),
                new FakePrivacyChannelControl()),
            new DiagnosticsViewModel(diagnostics),
            new ReportsViewModel(
                new ReportUseCase(new FakeReportJobQueue(), new FakeReportRepository(), clock),
                TempArtifactDirectory.CreatePath("reports-ui")),
            voice: null,
            voiceNavigation: null,
            search: null,
            data: data,
            meetings: meetings);
    }

    [Fact]
    public Task MainWindow_RestoresWindowStateAndRememberedSection() => RunInHeadlessSession(async () =>
    {
        using var directory = new TempArtifactDirectory("window-state");
        var store = new DesktopUiStateStore(directory.Path);
        store.Save(new DesktopUiState(
            new WindowPlacement(40, 50, 1000, 700),
            LastSectionIndex: (int)WorkspaceKind.Reports));

        using var shell = CreateShell();
        var window = new MainWindow
        {
            DataContext = shell,
            UiStateStore = store,
            InitialUiState = store.Load()
        };
        window.Show();
        await shell.InitializeAsync();

        Assert.Equal(1000, window.Width);
        Assert.Equal(700, window.Height);

        shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Reports;
        window.Close();

        var saved = store.Load();
        Assert.Equal((int)WorkspaceKind.Reports, saved.LastSectionIndex);
        Assert.NotNull(saved.MainWindow);
        Assert.Equal(1000, saved.MainWindow!.Width);
        Assert.Equal(700, saved.MainWindow.Height);
    });

    [Fact]
    public Task DialogWindow_FocusesTheSafeActionAndEscapeCancels() => RunInHeadlessSession(async () =>
    {
        var dialog = new DialogWindow
        {
            DataContext = new DialogConfirmRequest(
                "退出时光",
                "退出会停止采集与后台任务。确定要退出吗？",
                ConfirmText: "退出",
                CancelText: "取消",
                Destructive: true,
                DefaultConfirm: false)
        };
        dialog.Show();
        await WaitUntilAsync(() => dialog.IsVisible);
        Dispatcher.UIThread.RunJobs();

        var cancel = dialog.FindControl<Button>("CancelButton");
        Assert.NotNull(cancel);
        Assert.Same(cancel, dialog.FocusManager?.GetFocusedElement());

        dialog.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "Escape");
        await WaitUntilAsync(() => !dialog.IsVisible);
    });

    [Fact]
    public Task DialogWindow_FocusesThePrimaryActionWhenItIsTheDefault() => RunInHeadlessSession(async () =>
    {
        var dialog = new DialogWindow
        {
            DataContext = new DialogConfirmRequest(
                "保存设置",
                "设置已保存，是否立即重启？",
                ConfirmText: "立即重启",
                CancelText: "稍后",
                Destructive: false,
                DefaultConfirm: true)
        };
        dialog.Show();
        await WaitUntilAsync(() => dialog.IsVisible);
        Dispatcher.UIThread.RunJobs();

        Assert.Same(
            dialog.FindControl<Button>("ConfirmButton"),
            dialog.FocusManager?.GetFocusedElement());
        dialog.Close(false);
    });

    // xunit.v3 下每次 StartNew + Dispose 会话会因 Dispatcher 停止等待而挂起；
    // 改为程序集级共享会话，生命周期由测试宿主进程统一回收。
    private static readonly HeadlessUnitTestSession SharedHeadlessSession =
        HeadlessUnitTestSession.GetOrStartForAssembly(typeof(DesktopViewModelTests).Assembly);

    /// <summary>
    /// Dispatches onto the shared headless UI thread. The <c>Func&lt;Task&lt;int&gt;&gt;</c> shape is
    /// deliberate: passing a bare <c>Func&lt;Task&gt;</c> binds to the synchronous
    /// <c>Dispatch&lt;TResult&gt;(Func&lt;TResult&gt;)</c> overload, which returns <c>Task&lt;Task&gt;</c>.
    /// Awaiting that only awaits the outer task, so the test body keeps running unobserved and its
    /// assertions never fail the run.
    /// </summary>
    private static async Task RunInHeadlessSession(Func<Task> test)
    {
        await SharedHeadlessSession.Dispatch(
            async () =>
            {
                await test().ConfigureAwait(true);
                return 0;
            },
            CancellationToken.None).ConfigureAwait(false);
    }

    private static ActivityEvent CreateEvent(string id, OccurredTimestamp timestamp, string? contentId = null) =>
        new(
            id,
            timestamp,
            SourceKind.ScreenFrame,
            "TestApp",
            "Synthetic test event",
            mediaRef: contentId is null
                ? null
                : new ContentRef(contentId, ContentKind.ScreenshotPng, new string('0', 64), 100, timestamp.OccurredAtUtc, null));

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            // Headless sessions have no running main loop, so pending layout/render jobs only
            // execute when pumped explicitly; Task.Delay alone never materializes the visual tree.
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20);
        }

        Dispatcher.UIThread.RunJobs();
        Assert.True(condition());
    }


}
