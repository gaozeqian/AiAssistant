using System.Text.Json;
using AiAssistant.Application.Ports;
using AiAssistant.Application.UseCases;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using AiAssistant.Desktop.ViewModels;
using AiAssistant.Desktop.Views;
using AiAssistant.Testing.Common;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AiAssistant.Desktop.Tests;

/// <summary>
/// Guards the batch-1 UI fixes: primary-button states, the timeline empty state, the scrollable
/// answer pane, the two-step exit and the determinate progress curve.
/// </summary>
[Trait("Category", "UI")]
public sealed partial class DesktopViewModelTests
{
    [Fact]
    public Task PrimaryButton_PointerOverPaintsAccentHoverBrush() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateShell();
        await shell.InitializeAsync();
        var window = CreateSettingsWindow(shell, SettingsCategory.Capture);
        await WaitUntilAsync(() => PrimaryButton(window) is not null);

        var button = PrimaryButton(window);
        Assert.NotNull(button);
        var presenter = button!.GetVisualDescendants().OfType<ContentPresenter>().First();
        Assert.Equal(Color.Parse("#0078D4"), SolidColor(presenter.Background));

        ((IPseudoClasses)button.Classes).Set(":pointerover", true);
        Dispatcher.UIThread.RunJobs();
        // 关键回归：悬停必须仍是 accent 色，而不是 Fluent 的 10% 黑白叠加。
        // 背景有 120ms BrushTransition，等它收敛到目标色。
        await WaitUntilAsync(() => SolidColor(presenter.Background) == Color.Parse("#0A6CBF"));

        ((IPseudoClasses)button.Classes).Set(":pointerover", false);
        ((IPseudoClasses)button.Classes).Set(":pressed", true);
        Dispatcher.UIThread.RunJobs();
        await WaitUntilAsync(() => SolidColor(presenter.Background) == Color.Parse("#095A9E"));

        ((IPseudoClasses)button.Classes).Set(":pressed", false);
        Dispatcher.UIThread.RunJobs();
        window.Close();
    });

    [Fact]
    public Task Timeline_EmptyStateHiddenWhenEventsExist() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateShell();
        var window = new MainWindow { DataContext = shell };
        window.Show();
        await shell.InitializeAsync();

        // 空态由共享 EmptyState 渲染；列表与详情各有一个，事件出现后都必须让位。
        var empty = Assert.IsType<AiAssistant.Desktop.Controls.EmptyState>(
            ByAutomationName<Control>(window, "时间线列表空态"));
        Assert.True(empty.IsVisible);

        var timestamp = ((IClock)new SystemClock()).Now();
        shell.Timeline.Events.Add(new TimelineEventItem(CreateEvent("only-row", timestamp)));
        await WaitUntilAsync(() => !empty.IsVisible);
        Assert.False(empty.IsVisible);
        window.Close();
    });

    [Fact]
    public Task Search_AnswerIsHostedInScrollViewer() => RunInHeadlessSession(async () =>
    {
        var clock = new SystemClock();
        var timeline = new TimelineViewModel(
            new TimelineUseCase(new InMemoryEventRepository(), new FakeMediaStore(), clock));
        var timestamp = ((IClock)clock).Now();
        var evidence = new EvidenceReference(
            "E1",
            "cited",
            timestamp.LocalDate,
            timestamp.OccurredAtUtc,
            "TestApp",
            "Synthetic test event",
            "结构化证据摘录",
            false,
            "keyword+vector",
            0.5);
        var search = new SearchViewModel(
            new EvidenceSearchUseCase(new FakeEvidenceSearch(evidence), new FakeAnswerer(), clock),
            TempArtifactDirectory.CreatePath("search-scroll"));
        using var shell = new ShellViewModel(
            timeline,
            new CaptureControlViewModel(new CaptureControlUseCase(new FakeCaptureCoordinator(), new FakeAutoStartService())),
            new DiagnosticsViewModel(new DiagnosticsUseCase(
                new FakeCapabilityProvider(),
                new FakeMaintenanceService(),
                new FakeCaptureCoordinator(),
                new FakeReportJobQueue())),
            new ReportsViewModel(
                new ReportUseCase(new FakeReportJobQueue(), new FakeReportRepository(), clock),
                TempArtifactDirectory.CreatePath("reports-scroll")),
            voice: null,
            voiceNavigation: null,
            search: search);

        var window = new MainWindow { DataContext = shell };
        window.Show();
        await shell.InitializeAsync();
        shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Search;
        await WaitUntilAsync(() => AnswerBlock(window, search.Answer) is not null);

        var answer = AnswerBlock(window, search.Answer);
        Assert.NotNull(answer);
        // 长回答在最小窗口下必须能滚：祖辈里要有 ScrollViewer。
        Assert.NotNull(answer!.GetVisualAncestors().OfType<ScrollViewer>().FirstOrDefault());
        window.Close();
    });

    [Fact]
    public Task Quit_RequiresConfirmationAndKeepsRunningWhenCancelled() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateShell();
        var raised = 0;
        shell.ExitRequested += (_, _) => raised++;

        // No dialog service: a headless/mis-wired host must not quit silently.
        await shell.RequestQuitCommand.ExecuteAsync(null);
        Assert.False(shell.IsExitRequested);
        Assert.Equal(0, raised);

        var cancelled = new FakeDialogService(confirm: false);
        shell.DialogService = cancelled;
        await shell.RequestQuitCommand.ExecuteAsync(null);
        Assert.False(shell.IsExitRequested);
        Assert.Equal(0, raised);
        Assert.Equal(1, cancelled.ConfirmCount);

        var confirmed = new FakeDialogService(confirm: true);
        shell.DialogService = confirmed;
        await shell.RequestQuitCommand.ExecuteAsync(null);
        Assert.True(shell.IsExitRequested);
        Assert.Equal(1, raised);
        Assert.True(confirmed.LastRequest?.Destructive);
    });

    [Fact]
    public Task DesignTokens_AreRegisteredForBothThemes() => RunInHeadlessSession(() =>
    {
        Assert.Equal(13d, Avalonia.Application.Current!.Resources["FontSizeBody"]);
        Assert.Equal(12d, Avalonia.Application.Current.Resources["FontSizeCaption"]);
        Assert.Equal(16d, Avalonia.Application.Current.Resources["FontSizeTitle"]);
        Assert.Equal(22d, Avalonia.Application.Current.Resources["FontSizePage"]);
        Assert.Equal(new Thickness(24), Avalonia.Application.Current.Resources["SpaceXl"]);
        Assert.Equal(new CornerRadius(10), Avalonia.Application.Current.Resources["RadiusMd"]);
        // 按钮内边距此前是五组魔法值，现在全部走令牌。
        Assert.Equal(new Thickness(16, 9), Avalonia.Application.Current.Resources["ButtonPadding"]);
        Assert.Equal(new Thickness(14, 8), Avalonia.Application.Current.Resources["ButtonPaddingSecondary"]);
        Assert.Equal(new Thickness(6, 6), Avalonia.Application.Current.Resources["ButtonPaddingCompact"]);
        Assert.IsType<TimeSpan>(Avalonia.Application.Current.Resources["DurationBase"]);
        return Task.CompletedTask;
    });

    [Fact]
    public void ProgressPulse_IsMonotonicAndCapped()
    {
        var value = 0d;
        var previous = -1d;
        for (var i = 0; i < 500; i++)
        {
            value = ProgressPulseController.NextValue(value);
            Assert.True(value >= previous, $"progress went backwards at step {i}: {previous} -> {value}");
            Assert.True(value <= 95, $"progress exceeded the 95% ceiling: {value}");
            previous = value;
        }

        Assert.True(value >= 94.9, $"progress never approached the ceiling: {value}");
    }


    [Fact]
    public void DesignTokens_ReducedMotionZeroesDurations()
    {
        var resources = new ResourceDictionary();
        DesignTokens.AddTo(resources, reducedMotion: true);
        Assert.Equal(TimeSpan.Zero, resources["DurationFast"]);
        Assert.Equal(TimeSpan.Zero, resources["DurationBase"]);
        Assert.Equal(TimeSpan.Zero, resources["DurationSlow"]);
    }

    [Fact]
    public Task AccentTextBrush_MeetsAaOnCardBackground() => RunInHeadlessSession(() =>
    {
        foreach (var variant in new[] { ThemeVariant.Dark, ThemeVariant.Light })
        {
            var foreground = Resolve<ISolidColorBrush>("AccentTextBrush", variant);
            var background = Resolve<ISolidColorBrush>("CardBackgroundBrush", variant);
            var ratio = Contrast(foreground.Color, background.Color);
            Assert.True(ratio >= 4.5, $"{variant}: accent text contrast {ratio:0.00} < 4.5");
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task DangerButton_PointerOverUsesDangerBackground() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateShell();
        await shell.InitializeAsync();
        var window = CreateSettingsWindow(shell, SettingsCategory.Data);
        await WaitUntilAsync(() => DangerButton(window) is not null);

        var button = DangerButton(window);
        Assert.NotNull(button);
        var presenter = button!.GetVisualDescendants().OfType<ContentPresenter>().First();
        ((IPseudoClasses)button.Classes).Set(":pointerover", true);
        Dispatcher.UIThread.RunJobs();

        var expected = Resolve<ISolidColorBrush>("DangerBackgroundBrush", ThemeVariant.Light).Color;
        await WaitUntilAsync(() => SolidColor(presenter.Background) == expected);
        ((IPseudoClasses)button.Classes).Set(":pointerover", false);
        Dispatcher.UIThread.RunJobs();
        window.Close();
    });

    [Fact]
    public Task EvidenceList_ShowsEmptyStateUntilResultsArrive() => RunInHeadlessSession(async () =>
    {
        var clock = new SystemClock();
        var timeline = new TimelineViewModel(
            new TimelineUseCase(new InMemoryEventRepository(), new FakeMediaStore(), clock));
        var timestamp = ((IClock)clock).Now();
        var evidence = new EvidenceReference(
            "E1", "cited", timestamp.LocalDate, timestamp.OccurredAtUtc,
            "TestApp", "Synthetic test event", "结构化证据摘录", false, "keyword+vector", 0.5);
        var search = new SearchViewModel(
            new EvidenceSearchUseCase(new FakeEvidenceSearch(evidence), new FakeAnswerer(), clock),
            TempArtifactDirectory.CreatePath("search-empty"));
        using var shell = new ShellViewModel(
            timeline,
            new CaptureControlViewModel(new CaptureControlUseCase(new FakeCaptureCoordinator(), new FakeAutoStartService())),
            new DiagnosticsViewModel(new DiagnosticsUseCase(
                new FakeCapabilityProvider(), new FakeMaintenanceService(),
                new FakeCaptureCoordinator(), new FakeReportJobQueue())),
            new ReportsViewModel(
                new ReportUseCase(new FakeReportJobQueue(), new FakeReportRepository(), clock),
                TempArtifactDirectory.CreatePath("reports-empty")),
            voice: null, voiceNavigation: null, search: search);

        var window = new MainWindow { DataContext = shell };
        window.Show();
        await shell.InitializeAsync();
        shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Search;
        await WaitUntilAsync(() => ByAutomationName<Control>(window, "证据空态") is not null);

        var hint = Assert.IsType<AiAssistant.Desktop.Controls.EmptyState>(
            ByAutomationName<Control>(window, "证据空态"));
        Assert.True(hint.IsVisible);

        search.Query = "迁移";
        await search.SearchCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => !hint.IsVisible);
        Assert.False(hint.IsVisible);
        window.Close();
    });

    [Fact]
    public Task Reports_WeeklySwitchTogglesContentAndTitle() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateShell();
        var window = new MainWindow { DataContext = shell };
        window.Show();
        await shell.InitializeAsync();
        shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Reports;
        await WaitUntilAsync(() => shell.Reports.ShowDailyView);

        Assert.Equal("日报正文", shell.Reports.ContentTitle);
        shell.Reports.ShowWeeklyCommand.Execute(null);
        Assert.True(shell.Reports.IsWeeklyView);
        Assert.False(shell.Reports.ShowDailyView);
        Assert.Equal("周报正文", shell.Reports.ContentTitle);

        shell.Reports.ShowDailyCommand.Execute(null);
        Assert.False(shell.Reports.IsWeeklyView);
        Assert.Equal("日报正文", shell.Reports.ContentTitle);
        window.Close();
        await Task.CompletedTask;
    });

    [Fact]
    public Task Reports_WeeklyReportIsGeneratedInsideReportsTab() => RunInHeadlessSession(async () =>
    {
        var clock = new SystemClock();
        var range = new RangeReportUseCase(new FakeRangeReportService(), clock);
        var repository = new FakeWeeklyRepository();
        var weekly = new WeeklyReportUseCase(range, repository, clock);
        using var reports = new ReportsViewModel(
            new ReportUseCase(new FakeReportJobQueue(), new FakeReportRepository(), clock),
            TempArtifactDirectory.CreatePath("reports-weekly"),
            clock,
            range: range,
            weekly: weekly);

        Assert.True(reports.WeeklyReportCommand.CanExecute(null));
        await reports.WeeklyReportCommand.ExecuteAsync(null);
        Assert.Equal("# 区间报告", reports.WeeklyMarkdown);
        Assert.True(reports.HasWeeklyReport);
        Assert.True(reports.IsWeeklyView);
        Assert.Single(reports.WeeklyVersions);
        Assert.True(reports.ExportWeeklyCommand.CanExecute(null));

        // 生成（非强制）复用已有版本；强制重生成才追加新版本——与日报语义一致。
        await reports.WeeklyReportCommand.ExecuteAsync(null);
        Assert.Single(reports.WeeklyVersions);
        await reports.WeeklyRegenerateCommand.ExecuteAsync(null);
        Assert.Equal(2, reports.WeeklyVersions.Count);
        Assert.Equal(2, reports.SelectedWeeklyVersion!.Report.Version);
        // 存库的是序列化后的 RangeReport：导出前必须能反序列化回来。
        Assert.NotNull(WeeklyReportUseCase.ToRangeReport(reports.SelectedWeeklyVersion!.Report));
        await Task.CompletedTask;
    });

    [Fact]
    public Task Reports_WeeklyRhythmShowsHeatmapAndAppTransitions() => RunInHeadlessSession(async () =>
    {
        var clock = new SystemClock();
        var week = new DateOnly(2026, 11, 16);
        var payload = new RangeReport(
            week,
            week.AddDays(6),
            "# 周报",
            "{}",
            [],
            "none",
            false,
            null,
            null,
            null,
            [new HourlyActivityStat(DayOfWeek.Monday, 9, 3, week)],
            [new AppTransitionStat("Rider", "Chrome", 2, week)],
            ContextSwitchCount: 2);
        var range = new RangeReportUseCase(new FakeRangeReportService(payload), clock);
        var weekly = new WeeklyReportUseCase(range, new FakeWeeklyRepository(), clock);
        using var reports = new ReportsViewModel(
            new ReportUseCase(new FakeReportJobQueue(), new FakeReportRepository(), clock),
            TempArtifactDirectory.CreatePath("reports-rhythm"),
            clock,
            range: range,
            weekly: weekly);

        await reports.WeeklyReportCommand.ExecuteAsync(null);

        Assert.True(reports.HasWeeklyRhythm);
        Assert.Equal(7, reports.WeeklyHeatmapRows.Count);
        Assert.All(reports.WeeklyHeatmapRows, row => Assert.Equal(24, row.Cells.Count));
        var mondayNine = reports.WeeklyHeatmapRows[0].Cells[9];
        Assert.Equal(3, mondayNine.Count);
        Assert.True(mondayNine.Intensity > 0);
        var transition = Assert.Single(reports.WeeklyTransitions);
        Assert.Equal("Rider → Chrome", transition.DisplayText);
        Assert.Contains("最活跃时段 周一 09:00", reports.WeeklyRhythmSummary, StringComparison.Ordinal);

        InsightTimelineRequest? request = null;
        reports.InsightNavigationRequested += (_, value) => request = value;
        transition.OpenCommand.Execute(null);

        Assert.NotNull(request);
        Assert.Equal(week, request!.Date);
        Assert.Equal("Chrome", request.AppName);
    });

    [Fact]
    public Task Reports_RangeReport_GeneratesStoresCopiesAndPersistsTemplate() => RunInHeadlessSession(async () =>
    {
        var clock = new SystemClock();
        var history = new FakeRangeReportRepository();
        var preferences = new FakeUserPreferencesAdmin();
        var range = new RangeReportUseCase(new FakeRangeReportService(), clock, history: history);
        using var reports = new ReportsViewModel(
            new ReportUseCase(new FakeReportJobQueue(), new FakeReportRepository(), clock),
            TempArtifactDirectory.CreatePath("reports-range"),
            clock,
            range: range,
            preferences: preferences);

        reports.ShowRangeCommand.Execute(null);
        Assert.True(reports.IsRangeView);
        Assert.False(reports.ShowDailyView);

        reports.RangeFromDate = new DateTimeOffset(DateTime.Today.AddDays(-2));
        reports.RangeToDate = new DateTimeOffset(DateTime.Today);
        await reports.RangeGenerateCommand.ExecuteAsync(null);

        Assert.True(reports.HasRangeReport);
        Assert.Single(reports.RangeVersions);
        Assert.Equal(1, reports.SelectedRangeVersion!.Record.Version);
        Assert.True(reports.HasRangeMarkdown);
        Assert.Contains("v1", reports.RangeVersionText, StringComparison.Ordinal);
        Assert.Contains("~", reports.RangeVersionText, StringComparison.Ordinal);

        string? copied = null;
        reports.ClipboardWriter = text =>
        {
            copied = text;
            return Task.CompletedTask;
        };
        await reports.CopyMarkdownCommand.ExecuteAsync(null);
        Assert.Equal(reports.RangeMarkdown, copied);
        Assert.Contains("已复制", reports.CopyStatusMessage, StringComparison.Ordinal);

        reports.SelectedTemplate = reports.TemplateOptions.First(option => option.Kind == ReportTemplateKind.Weekly);
        Assert.False(reports.IncludeStandup);
        await WaitUntilAsync(() => preferences.Current.ReportTemplate == ReportTemplateKind.Weekly);

        await reports.RangeGenerateCommand.ExecuteAsync(null);
        Assert.Equal(2, reports.RangeVersions.Count);

        // 反向日期自动交换，而不是生成空白/报错。
        reports.RangeFromDate = new DateTimeOffset(DateTime.Today);
        reports.RangeToDate = new DateTimeOffset(DateTime.Today.AddDays(-2));
        await reports.RangeGenerateCommand.ExecuteAsync(null);
        Assert.True(reports.RangeFromDate <= reports.RangeToDate);
        Assert.Equal(3, reports.RangeVersions.Count);
        Assert.Equal(3, reports.SelectedRangeVersion!.Record.Version);
    });

    [Fact]
    public Task Timeline_InsightNavigationAppliesDateAppAndSourceFilters() => RunInHeadlessSession(async () =>
    {
        var clock = new SystemClock();
        var date = DateOnly.FromDateTime(DateTime.Today);
        var at = DateTime.Today.AddHours(9);
        OccurredTimestamp Timestamp(int minutes) =>
            OccurredTimestamp.FromInstant(at.AddMinutes(minutes), TimeZoneInfo.Local);
        var repository = new InMemoryEventRepository();
        repository.Events.Add(new ActivityEvent(
            "rider-window", Timestamp(0), SourceKind.WindowActivity, "Rider", "迁移方案"));
        repository.Events.Add(new ActivityEvent(
            "rider-file", Timestamp(10), SourceKind.FileActivity, "Rider", "迁移方案.cs"));
        repository.Events.Add(new ActivityEvent(
            "chrome", Timestamp(20), SourceKind.WindowActivity, "Chrome", "周会"));
        using var timeline = new TimelineViewModel(
            new TimelineUseCase(repository, new FakeMediaStore(), clock));

        await timeline.InitializeAsync();
        await timeline.NavigateToDateAsync(date, "Rider", SourceKind.WindowActivity);

        Assert.Equal("Rider", timeline.SelectedAppFilter.Value);
        Assert.Equal(SourceKind.WindowActivity, timeline.SelectedSourceFilter.Value);
        Assert.Single(timeline.Events);
        Assert.Equal("rider-window", timeline.Events[0].Event.Id);
    });

    [Fact]
    public Task Reports_WeeklyInsightsDrillDownToTimeline() => RunInHeadlessSession(async () =>
    {
        var clock = new SystemClock();
        var date = DateOnly.FromDateTime(DateTime.Today);
        var (weekStart, weekEnd) = RangeReportUseCase.WeekContaining(date);
        var repository = new FakeWeeklyRepository();
        var insight = new WeeklyInsight(
            "deep-work",
            "深度工作块",
            "最长深度工作块 45 分钟（Rider）。",
            date,
            "Rider",
            EvidenceCount: 45);
        var rangeReport = new RangeReport(
            weekStart,
            weekEnd,
            "# 周报\n\n## 周度洞察\n- **深度工作块**：45 分钟",
            "{}",
            [],
            "fake",
            false,
            null,
            null,
            [insight]);
        await repository.AppendAsync(
            weekStart,
            weekEnd,
            rangeReport.Markdown,
            JsonSerializer.Serialize(rangeReport),
            "fake",
            ReportTriggerSource.Manual,
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        var range = new RangeReportUseCase(new FakeRangeReportService(), clock);
        var weekly = new WeeklyReportUseCase(range, repository, clock);
        using var reports = new ReportsViewModel(
            new ReportUseCase(new FakeReportJobQueue(), new FakeReportRepository(), clock),
            TempArtifactDirectory.CreatePath("reports-insights"),
            clock,
            range: range,
            weekly: weekly);
        await reports.InitializeAsync();

        Assert.True(reports.HasWeeklyInsights);
        Assert.Single(reports.WeeklyInsights);
        InsightTimelineRequest? request = null;
        reports.InsightNavigationRequested += (_, value) => request = value;
        reports.OpenInsightTimelineCommand.Execute(reports.WeeklyInsights[0]);

        Assert.NotNull(request);
        Assert.Equal(date, request!.Date);
        Assert.Equal("Rider", request.AppName);
    });

    [Fact]
    public Task Reports_WeeklyInsightDetailWrapsInsteadOfClipping() => RunInHeadlessSession(async () =>
    {
        var clock = new SystemClock();
        var date = DateOnly.FromDateTime(DateTime.Today);
        var (weekStart, weekEnd) = RangeReportUseCase.WeekContaining(date);
        const string detail = "Rider → Chrome 共 7 次，是本期最大的上下文切换；可合并同类任务或延后消息处理。";
        var insight = new WeeklyInsight("switch", "减少最大切换", detail, date, "Rider", EvidenceCount: 7);
        var rangeReport = new RangeReport(
            weekStart,
            weekEnd,
            "# 周报\n\n## 周度洞察\n- **减少最大切换**：Rider → Chrome",
            "{}",
            [],
            "fake",
            false,
            null,
            null,
            [insight]);
        var repository = new FakeWeeklyRepository();
        await repository.AppendAsync(
            weekStart,
            weekEnd,
            rangeReport.Markdown,
            JsonSerializer.Serialize(rangeReport),
            "fake",
            ReportTriggerSource.Manual,
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        var range = new RangeReportUseCase(new FakeRangeReportService(), clock);
        var weekly = new WeeklyReportUseCase(range, repository, clock);
        using var reports = new ReportsViewModel(
            new ReportUseCase(new FakeReportJobQueue(), new FakeReportRepository(), clock),
            TempArtifactDirectory.CreatePath("reports-insight-wrap"),
            clock,
            range: range,
            weekly: weekly);
        await reports.InitializeAsync();
        reports.ShowWeeklyCommand.Execute(null);

        using var shell = CreateFullShell(reports: reports);
        var window = new MainWindow { DataContext = shell, Width = 1240, Height = 800 };
        window.Show();
        await shell.InitializeAsync();
        shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Reports;
        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<TextBlock>()
            .Any(block => block.Text == detail));

        var text = window.GetVisualDescendants().OfType<TextBlock>().Single(block => block.Text == detail);
        Assert.True(
            text.DesiredSize.Width <= text.Bounds.Width + 1,
            $"洞察正文被裁剪：需要 {text.DesiredSize.Width:F0}px，实际 {text.Bounds.Width:F0}px");

        // Full-width detail row: the text must stay inside the card, not slide under the button.
        var card = text.GetVisualAncestors().OfType<Border>().First();
        var textRight = text.TranslatePoint(new Point(text.Bounds.Width, 0), window)!.Value.X;
        var cardRight = card.TranslatePoint(new Point(card.Bounds.Width, 0), window)!.Value.X;
        Assert.True(
            textRight <= cardRight + 0.5,
            $"洞察正文超出卡片：正文右缘 {textRight:F0}px，卡片右缘 {cardRight:F0}px");
        window.Close();
    });

    [Fact]
    public Task Reports_CategoryOverridesParseAndPersist() => RunInHeadlessSession(async () =>
    {
        var clock = new SystemClock();
        var preferences = new FakeUserPreferencesAdmin();
        using var reports = new ReportsViewModel(
            new ReportUseCase(new FakeReportJobQueue(), new FakeReportRepository(), clock),
            TempArtifactDirectory.CreatePath("reports-categories"),
            clock,
            preferences: preferences);
        reports.CategoryOverridesText = "Rider=文档\nSlack=沟通\n坏行";

        await reports.SaveCategoryOverridesCommand.ExecuteAsync(null);

        Assert.Equal("Documentation", preferences.Current.AppCategoryOverrides?["Rider"]);
        Assert.Equal("Communication", preferences.Current.AppCategoryOverrides?["Slack"]);
        Assert.Contains("忽略 1 行", reports.CategoryOverridesStatusMessage, StringComparison.Ordinal);
        Assert.Contains("Rider=文档", reports.CategoryOverridesText, StringComparison.Ordinal);
    });

    private sealed class FakeWeeklyRepository : IWeeklyReportRepository
    {
        private readonly List<WeeklyReport> _reports = [];

        public Task<WeeklyReport?> GetLatestAsync(DateOnly weekStart, CancellationToken ct) =>
            Task.FromResult(_reports
                .Where(report => report.WeekStart == weekStart)
                .OrderByDescending(report => report.Version)
                .FirstOrDefault());

        public Task<IReadOnlyList<WeeklyReport>> ListVersionsAsync(DateOnly weekStart, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WeeklyReport>>(_reports
                .Where(report => report.WeekStart == weekStart)
                .OrderByDescending(report => report.Version)
                .ToList());

        public Task<WeeklyReport> AppendAsync(
            DateOnly weekStart,
            DateOnly weekEnd,
            string markdown,
            string payloadJson,
            string modelId,
            ReportTriggerSource triggerSource,
            DateTimeOffset generatedAtUtc,
            CancellationToken ct)
        {
            var version = _reports.Count(report => report.WeekStart == weekStart) + 1;
            var report = new WeeklyReport(
                $"weekly-{version}", weekStart, weekEnd, version, markdown, payloadJson, modelId, triggerSource, generatedAtUtc);
            _reports.Add(report);
            return Task.FromResult(report);
        }
    }

    [Fact]
    public Task Reports_ScheduleEditorBindsAndCollapsesOnModeSwitch() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateShell();
        var window = CreateSettingsWindow(shell, SettingsCategory.Reports);
        await shell.InitializeAsync();
        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<Expander>()
            .Any(item => item.Name == "DailyScheduleExpander"));

        var expander = window.GetVisualDescendants().OfType<Expander>()
            .First(item => item.Name == "DailyScheduleExpander");
        Assert.False(expander.IsExpanded);

        shell.Reports.IsDailyScheduleExpanded = true;
        await WaitUntilAsync(() => expander.IsExpanded);
        Assert.True(expander.IsExpanded);

        // 切换 日报/周报 时两块都收起，避免下次进入还是展开态。
        shell.Reports.ShowWeeklyCommand.Execute(null);
        Assert.False(shell.Reports.IsDailyScheduleExpanded);
        Assert.False(expander.IsExpanded);
        window.Close();
        await Task.CompletedTask;
    });

    [Fact]
    public Task DiagnosticsLogs_ColorLevelsAndKeepCategoryNeutral() => RunInHeadlessSession(async () =>
    {
        var clock = new SystemClock();
        var diagnostics = new DiagnosticsViewModel(new DiagnosticsUseCase(
            new FakeCapabilityProvider(),
            new FakeMaintenanceService(),
            new FakeCaptureCoordinator(),
            new FakeReportJobQueue(),
            logReader: new FakeDiagnosticLogReader(
                new DiagnosticLogEntry(DateTimeOffset.UtcNow, "Information", "AppRuntime", "Runtime initialized cleanly."),
                new DiagnosticLogEntry(DateTimeOffset.UtcNow, "Warning", "CapturePipeline", "One frame was dropped."),
                new DiagnosticLogEntry(DateTimeOffset.UtcNow, "Error", "Storage", "Write failed."))));
        using var shell = new ShellViewModel(
            new TimelineViewModel(new TimelineUseCase(new InMemoryEventRepository(), new FakeMediaStore(), clock)),
            new CaptureControlViewModel(new CaptureControlUseCase(new FakeCaptureCoordinator(), new FakeAutoStartService())),
            diagnostics,
            new ReportsViewModel(
                new ReportUseCase(new FakeReportJobQueue(), new FakeReportRepository(), clock),
                TempArtifactDirectory.CreatePath("diagnostics-log-tone")));

        await diagnostics.RefreshCommand.ExecuteAsync(null);
        await shell.InitializeAsync();
        var window = CreateDiagnosticsWindow(shell);
        window.GetVisualDescendants().OfType<Views.Diagnostics.DiagnosticsView>().Single().SelectTab(3);
        await WaitUntilAsync(() => TextBlockWithText(window, "警告") is not null);

        var variant = Avalonia.Application.Current!.ActualThemeVariant;
        var primary = Resolve<ISolidColorBrush>("TextPrimaryBrush", variant).Color;
        var muted = Resolve<ISolidColorBrush>("MutedBrush", variant).Color;
        var warning = Resolve<ISolidColorBrush>("WarningForegroundBrush", variant).Color;
        var danger = Resolve<ISolidColorBrush>("DangerForegroundBrush", variant).Color;
        var accent = Resolve<ISolidColorBrush>("AccentBrush", variant).Color;

        // 级别必须按严重程度分色，且信息级仍是正文色。
        Assert.Equal(primary, SolidColor(TextBlockWithText(window, "信息")!.Foreground));
        Assert.Equal(warning, SolidColor(TextBlockWithText(window, "警告")!.Foreground));
        Assert.Equal(danger, SolidColor(TextBlockWithText(window, "错误")!.Foreground));

        // 类别是静态元数据：不能再用强调色（会被读成链接）。
        var category = SolidColor(TextBlockWithText(window, "CapturePipeline")!.Foreground);
        Assert.Equal(muted, category);
        Assert.NotEqual(accent, category);

        window.Close();
    });

    [Fact]
    public Task DiagnosticsLogs_HeaderAndRowsShareColumnOffsets() => RunInHeadlessSession(async () =>
    {
        var clock = new SystemClock();
        var diagnostics = new DiagnosticsViewModel(new DiagnosticsUseCase(
            new FakeCapabilityProvider(),
            new FakeMaintenanceService(),
            new FakeCaptureCoordinator(),
            new FakeReportJobQueue(),
            logReader: new FakeDiagnosticLogReader(
                new DiagnosticLogEntry(DateTimeOffset.UtcNow, "Information", "App", "Short category."),
                new DiagnosticLogEntry(DateTimeOffset.UtcNow.AddSeconds(-1), "Warning", "CapturePipelineLong", "Longer category."))));
        using var shell = new ShellViewModel(
            new TimelineViewModel(new TimelineUseCase(new InMemoryEventRepository(), new FakeMediaStore(), clock)),
            new CaptureControlViewModel(new CaptureControlUseCase(new FakeCaptureCoordinator(), new FakeAutoStartService())),
            diagnostics,
            new ReportsViewModel(
                new ReportUseCase(new FakeReportJobQueue(), new FakeReportRepository(), clock),
                TempArtifactDirectory.CreatePath("diagnostics-log-columns")));

        await diagnostics.RefreshCommand.ExecuteAsync(null);
        await shell.InitializeAsync();
        var window = CreateDiagnosticsWindow(shell);
        window.GetVisualDescendants().OfType<Views.Diagnostics.DiagnosticsView>().Single().SelectTab(3);
        await WaitUntilAsync(() => TextBlockWithText(window, "消息") is not null);
        window.UpdateLayout();

        var list = window.GetVisualDescendants().OfType<ItemsControl>()
            .Single(control => ReferenceEquals(control.ItemsSource, diagnostics.RecentLogs));
        var row = list.GetVisualDescendants().OfType<Grid>().First();

        // 表头与数据行此前各自用 Auto 列，粗类别一出现右侧三列就全部错位。
        string[] headers = ["时间", "级别", "类别", "消息"];
        for (var column = 0; column < headers.Length; column++)
        {
            var header = TextBlockWithText(window, headers[column]);
            var cell = Assert.IsType<TextBlock>(row.Children[column]);
            var headerLeft = header!.TranslatePoint(new Point(0, 0), window);
            var cellLeft = cell.TranslatePoint(new Point(0, 0), window);
            Assert.NotNull(headerLeft);
            Assert.NotNull(cellLeft);
            Assert.InRange(Math.Abs(headerLeft!.Value.X - cellLeft!.Value.X), 0, 0.5);
        }

        window.Close();
    });

    [Fact]
    public void Shell_FirstRunExplainsTrayAndDismissPersists()
    {
        var clock = new SystemClock();
        var preferences = new FakeUserPreferencesAdmin();
        using var shell = new ShellViewModel(
            new TimelineViewModel(new TimelineUseCase(new InMemoryEventRepository(), new FakeMediaStore(), clock)),
            new CaptureControlViewModel(new CaptureControlUseCase(new FakeCaptureCoordinator(), new FakeAutoStartService())),
            new DiagnosticsViewModel(new DiagnosticsUseCase(
                new FakeCapabilityProvider(), new FakeMaintenanceService(),
                new FakeCaptureCoordinator(), new FakeReportJobQueue())),
            new ReportsViewModel(
                new ReportUseCase(new FakeReportJobQueue(), new FakeReportRepository(), clock),
                TempArtifactDirectory.CreatePath("tray-notice")),
            preferences: preferences);

        // 全新安装：显示窗口并说明"关闭＝隐藏到托盘"，且不因缺少模型编辑器而误报"未配置模型"。
        Assert.True(shell.IsFirstRun);
        Assert.True(shell.IsTrayNoticeVisible);
        Assert.False(shell.NeedsModelSetup);

        shell.DismissTrayNoticeCommand.Execute(null);

        Assert.False(shell.IsTrayNoticeVisible);
        Assert.True(preferences.TrayNoticeSeen);
        // 确认过一次后，下次启动不再弹说明，也不再强制显示窗口。
        Assert.False(shell.IsFirstRun);
    }

    [Fact]
    public Task Shell_StatusLineIsALiveRegion() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateShell();
        var window = new MainWindow { DataContext = shell };
        window.Show();
        await shell.InitializeAsync();

        // 状态行只在 LiveRegion 里才会被 Narrator/VoiceOver 播报；此前全程静默。
        var status = window.GetVisualDescendants().OfType<TextBlock>()
            .First(block => block.Classes.Contains("liveStatus"));
        Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(status));

        window.Close();
        await Task.CompletedTask;
    });

    [Fact]
    public Task Timeline_SidebarShrinksInCompactWidth() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateShell();
        var window = new MainWindow { DataContext = shell, Width = 1500, Height = 800 };
        window.Show();
        await shell.InitializeAsync();
        shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Timeline;
        await WaitUntilAsync(() => LayoutGrid(window) is not null);

        var grid = LayoutGrid(window)!;
        Assert.Equal(360, grid.ColumnDefinitions[0].Width.Value, 1);

        window.Width = 900;
        await WaitUntilAsync(() => Math.Abs(grid.ColumnDefinitions[0].Width.Value - 300) < 1);
        Assert.Equal(300, grid.ColumnDefinitions[0].Width.Value, 1);

        window.Width = 1500;
        await WaitUntilAsync(() => Math.Abs(grid.ColumnDefinitions[0].Width.Value - 360) < 1);
        window.Close();
    });

    [Fact]
    public Task Privacy_StacksCardColumnsInCompactWidth() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateShell();
        await shell.InitializeAsync();
        var window = CreateSettingsWindow(shell, SettingsCategory.Capture, width: 1600, height: 900);
        await WaitUntilAsync(() => Named<Border>(window, "CardPrivacy") is not null);

        var capture = Named<Border>(window, "CardCapture")!;
        var privacy = Named<Border>(window, "CardPrivacy")!;
        var transparency = Named<Border>(window, "CardTransparency")!;
        Assert.Equal(0, Grid.GetRow(privacy));
        Assert.Equal(1, Grid.GetColumn(privacy));
        Assert.Equal(1, Grid.GetRow(transparency));
        Assert.Equal(2, Grid.GetColumnSpan(transparency));

        window.Width = 900;
        await WaitUntilAsync(() => Grid.GetRow(privacy) == 1);

        // 窄屏：两张卡改为纵向堆叠，占满整行；透明度卡排在其后而不是被覆盖。
        Assert.Equal(0, Grid.GetRow(capture));
        Assert.Equal(1, Grid.GetRow(privacy));
        Assert.Equal(0, Grid.GetColumn(privacy));
        Assert.Equal(1, Grid.GetColumnSpan(privacy));
        Assert.Equal(2, Grid.GetRow(transparency));
        Assert.Equal(1, Grid.GetColumnSpan(transparency));

        window.Width = 1600;
        await WaitUntilAsync(() => Grid.GetRow(privacy) == 0);
        Assert.Equal(1, Grid.GetColumn(privacy));
        Assert.Equal(1, Grid.GetRow(transparency));
        window.Close();
    });

    [Fact]
    public async Task Shell_SwitchingWorkspacesKeepsSettingsEditsInTheirCategory()
    {
        using var shell = CreateShell();
        await shell.InitializeAsync();

        shell.Capture.BlacklistText = "私人银行网银";
        Assert.True(shell.Capture.HasUnsavedChanges);

        // Settings are no longer a main-window page; switching workspaces must not discard edits
        // stored in the settings category. The settings window owns the save/discard prompt.
        shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Timeline;
        Assert.Equal((int)WorkspaceKind.Timeline, shell.SelectedWorkspaceIndex);
        Assert.True(shell.Capture.HasUnsavedChanges);
        Assert.Contains(shell.SettingsWindow!.Categories, category => category.Key == SettingsCategory.Capture);
    }

    [Fact]
    public void Retention_DirtyFlagTracksEditsAgainstAppliedPolicy()
    {
        var data = new DataManagementViewModel(new FakeDataDeletionService());
        Assert.False(data.HasUnsavedChanges);

        data.MediaRetentionDays += 1;
        Assert.True(data.HasUnsavedChanges);

        data.MediaRetentionDays -= 1;
        Assert.False(data.HasUnsavedChanges);
    }

    [Fact]
    public void HighContrastPalette_CoversEverySemanticKey()
    {
        foreach (var isDark in new[] { false, true })
        {
            var normal = ShellTheme.BuildThemeDictionary(isDark);
            var highContrast = ShellTheme.BuildHighContrastDictionary(isDark);

            // 少一个键，DynamicResource 在 HC 下就会解析失败并回落到框架默认色。
            var missing = normal.Keys.Except(highContrast.Keys).Select(key => key.ToString()).ToArray();
            Assert.Empty(missing);
        }
    }

    [Fact]
    public void HighContrastPalette_KeepsTextAtTripleA()
    {
        foreach (var isDark in new[] { false, true })
        {
            var palette = ShellTheme.BuildHighContrastDictionary(isDark);
            Color ColorOf(string key) =>
                Assert.IsAssignableFrom<ISolidColorBrush>(palette[key]).Color;

            Assert.True(Contrast(ColorOf("TextPrimaryBrush"), ColorOf("CardBackgroundBrush")) >= 7);
            Assert.True(Contrast(ColorOf("MutedBrush"), ColorOf("CardBackgroundBrush")) >= 7);
            Assert.True(Contrast(ColorOf("HeaderTextSecondaryBrush"), ColorOf("HeaderBackgroundBrush")) >= 7);
            // 主按钮是反色填充：底 = 前景色，字 = 背景色。
            Assert.True(Contrast(ColorOf("OnAccentBrush"), ColorOf("AccentBrush")) >= 7);
        }
    }

    [Fact]
    public Task HighContrastPalette_AppliesToBothVariantsWithSeparateDictionaries() => RunInHeadlessSession(() =>
    {
        var app = Avalonia.Application.Current!;
        try
        {
            // 同一个 ResourceDictionary 实例挂到 Light/Dark 两个键下会抛 "already has a parent"；
            // 这个问题只在真实平台开高对比度时才会暴露，headless 默认走非 HC 分支。
            ShellTheme.ApplyPalette(app, highContrast: true);

            Assert.True(app.TryFindResource("CardBackgroundBrush", ThemeVariant.Light, out var light));
            Assert.True(app.TryFindResource("CardBackgroundBrush", ThemeVariant.Dark, out var dark));
            Assert.NotSame(light, dark);
            Assert.Equal(
                Assert.IsAssignableFrom<ISolidColorBrush>(light).Color,
                Assert.IsAssignableFrom<ISolidColorBrush>(dark).Color);
        }
        finally
        {
            ShellTheme.ApplyPalette(app, highContrast: false);
        }

        return Task.CompletedTask;
    });

    [Fact]
    public void HighContrastDetection_IsFalseWithoutPlatformSettings() =>
        Assert.False(ShellTheme.IsHighContrast(null));

    [Fact]
    public Task Window_F1OpensShortcutHelpAndEscapeClosesIt() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateShell();
        var window = new MainWindow { DataContext = shell };
        window.Show();
        await shell.InitializeAsync();
        window.Activate();

        window.KeyPress(Key.F1, RawInputModifiers.None, PhysicalKey.F1, "F1");
        await WaitUntilAsync(() => shell.IsShortcutHelpVisible);
        Assert.True(shell.IsShortcutHelpVisible);

        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "Escape");
        await WaitUntilAsync(() => !shell.IsShortcutHelpVisible);
        Assert.False(shell.IsShortcutHelpVisible);
        window.Close();
    });

    [Fact]
    public async Task Shell_ShowsFailureBadgeWhenBackgroundJobFails()
    {
        using var shell = CreateShell();
        Assert.False(shell.HasFailedJobs);

        shell.Diagnostics.RecentJobs.Add(new ReportJobItem(new ReportJob(
            "job-failed",
            new DateOnly(2026, 12, 1),
            ReportTriggerSource.ScheduledDaily,
            false,
            DateTimeOffset.UtcNow,
            ReportJobStatus.Failed)));

        // 顶栏徽标绑定的是 Shell 的属性，通知必须从 Diagnostics 冒泡上来。
        Assert.True(shell.Diagnostics.HasFailedJobs);
        Assert.True(shell.HasFailedJobs);

        shell.Diagnostics.RecentJobs.Clear();
        Assert.False(shell.HasFailedJobs);
        await Task.CompletedTask;
    }

    [Fact]
    public Task Reports_MarkdownBodyFillsReadingArea() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateShell();
        var window = new MainWindow { DataContext = shell, Width = 1800, Height = 900 };
        window.Show();
        await shell.InitializeAsync();
        shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Reports;
        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<Markdown.Avalonia.MarkdownScrollViewer>().Any());

        var body = window.GetVisualDescendants().OfType<Markdown.Avalonia.MarkdownScrollViewer>().First();
        // 正文自适应铺满阅读区：不再停在旧的 920px 限宽上。
        Assert.True(body.Bounds.Width > 920, $"expected the body to fill the pane, width={body.Bounds.Width}");
        window.Close();
    });

    [Fact]
    public async Task Shell_ProgrammaticNavigationStillWorksWithSettingsEditsPending()
    {
        using var shell = CreateShell();
        await shell.InitializeAsync();
        shell.Capture.BlacklistText += Environment.NewLine + "测试关键字";
        Assert.True(shell.Capture.HasUnsavedChanges);

        // 语音命令 / 深链走 ShowReports：意图已经明确，不应被设置窗口里的未保存状态拦住。
        shell.ShowReports();

        Assert.Equal((int)WorkspaceKind.Reports, shell.SelectedWorkspaceIndex);
    }

    [Fact]
    public Task Reports_MoreMenuItemsCarryCommands() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateShell();
        var window = new MainWindow { DataContext = shell };
        window.Show();
        await shell.InitializeAsync();
        shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Reports;
        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<Button>()
            .Any(button => AutomationProperties.GetName(button) == "更多报告操作"));

        var more = window.GetVisualDescendants().OfType<Button>()
            .First(button => AutomationProperties.GetName(button) == "更多报告操作");
        var flyout = Assert.IsType<MenuFlyout>(more.Flyout);
        flyout.ShowAt(more);

        // 菜单在独立的弹出树里，DataContext 必须从宿主继承下来，否则三项点了都没反应。
        await WaitUntilAsync(() => flyout.Items.OfType<MenuItem>().All(item => item.Command is not null));

        var items = flyout.Items.OfType<MenuItem>().ToArray();
        Assert.Equal(3, items.Length);
        Assert.All(items, item => Assert.NotNull(item.Command));
        flyout.Hide();
        window.Close();
    });

    [Fact]
    public async Task Shell_ShowSearchRaisesFocusRequest()
    {
        using var shell = CreateShell();
        var raised = 0;
        shell.SearchFocusRequested += (_, _) => raised++;

        shell.ShowSearchCommand.Execute(null);

        Assert.Equal(1, raised);
        await Task.CompletedTask;
    }

    private static T? Named<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().FirstOrDefault(control => control.Name == name);

    private static Grid? LayoutGrid(Window window) =>
        window.GetVisualDescendants().OfType<Grid>().FirstOrDefault(grid => grid.Name == "LayoutGrid");

    private static TextBlock? TextBlockWithText(Window window, string text) =>
        window.GetVisualDescendants().OfType<TextBlock>()
            .FirstOrDefault(block => block.Text == text && block.IsEffectivelyVisible);

    private static Button? DangerButton(Window window) =>
        window.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(button => button.Classes.Contains("danger") && button.IsEffectivelyVisible);

    private static TextBlock? EmptyEvidenceHint(Window window) =>
        window.GetVisualDescendants().OfType<TextBlock>()
            .FirstOrDefault(block => block.Text?.StartsWith("暂无证据", StringComparison.Ordinal) == true);

    private static T Resolve<T>(string key, ThemeVariant variant) where T : class
    {
        Assert.True(Avalonia.Application.Current!.TryFindResource(key, variant, out var value), $"missing resource {key}");
        return Assert.IsAssignableFrom<T>(value);
    }

    private static double Contrast(Color first, Color second)
    {
        var a = Luminance(first);
        var b = Luminance(second);
        var (high, low) = a >= b ? (a, b) : (b, a);
        return (high + 0.05) / (low + 0.05);
    }

    private static double Luminance(Color color)
    {
        static double Channel(byte value)
        {
            var c = value / 255d;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Channel(color.R)) + (0.7152 * Channel(color.G)) + (0.0722 * Channel(color.B));
    }

    private static Button? PrimaryButton(Window window) =>
        window.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(button => button.Classes.Contains("primary") && button.IsEffectivelyVisible);

    private static TextBlock? AnswerBlock(Window window, string answer) =>
        window.GetVisualDescendants().OfType<TextBlock>()
            .FirstOrDefault(block => block.Text == answer && block.IsEffectivelyVisible);

    private static Color SolidColor(IBrush? brush) =>
        Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;
}
