using AiAssistant.Application.Ports;
using AiAssistant.Application.UseCases;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using AiAssistant.Desktop.ViewModels;
using AiAssistant.Desktop.Views;
using AiAssistant.Testing.Common;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AiAssistant.Desktop.Tests;

/// <summary>
/// End-to-end flows against the real shell. Every test shows a real <see cref="MainWindow"/>, binds real
/// view models and drives the same input pipeline a user does (key presses, pointer clicks, UIA peers);
/// only the ports behind the view models are fakes. Nothing here substitutes a simplified view.
/// </summary>
[Trait("Category", "UI")]
public sealed partial class DesktopViewModelTests
{
    private static readonly string[] AllSectionHeaders =
    [
        "时间线", "检索与问答", "日报/周报", "隐私与控制", "语音", "数据与导出", "设置", "本地诊断", "会议",
    ];

    // ---------------------------------------------------------------- layout

    [Fact]
    public Task E2E_EveryTabFitsTheWindowAtMinimumAndDefaultSize() => RunInHeadlessSession(async () =>
    {
        foreach (var (width, height) in new[] { (860, 660), (1240, 800) })
        {
            using var shell = CreateFullShell();
            var window = new MainWindow { DataContext = shell, Width = width, Height = height };
            window.Show();
            await shell.InitializeAsync();

            foreach (var header in AllSectionHeaders)
            {
                ClickTab(window, header);
                var section = Array.IndexOf(AllSectionHeaders, header);
                await WaitUntilAsync(() => window.GetVisualDescendants().OfType<TabControl>().Single().SelectedIndex == section);
                Dispatcher.UIThread.RunJobs();

                var client = window.ClientSize;
                foreach (var control in VisibleControls(window))
                {
                    if (control is ScrollBar or ScrollViewer or Border or Panel or Popup or DatePickerPresenter or Avalonia.Controls.Shapes.Path or Viewbox
                        || control.GetVisualAncestors().OfType<Viewbox>().Any())
                    {
                        continue;
                    }

                    var origin = control.TranslatePoint(new Point(0, 0), window);
                    Assert.True(origin is not null, $"{width}px 「{header}」: {control.GetType().Name} 无法定位");
                    var right = origin!.Value.X + control.Bounds.Width;
                    Assert.True(
                        right <= client.Width + 0.5 && origin.Value.X >= -0.5,
                        $"{width}px 「{header}」: {Describe(control)} 横向超出窗口（x={origin.Value.X:F0}..{right:F0}，窗口 {client.Width:F0}）");
                }

                foreach (var text in VisibleControls(window).OfType<TextBlock>())
                {
                    if (string.IsNullOrWhiteSpace(text.Text) || text.TextWrapping != TextWrapping.NoWrap || text.TextTrimming != TextTrimming.None)
                    {
                        continue;
                    }

                    var wanted = text.DesiredSize.Width - text.Margin.Left - text.Margin.Right;
                    Assert.True(
                        wanted <= text.Bounds.Width + 1,
                        $"{width}px 「{header}」: 文字「{text.Text}」被裁剪（需要 {wanted:F0}px，实际 {text.Bounds.Width:F0}px）");
                }
            }

            window.Close();
        }
    });

    [Fact]
    public Task E2E_HeaderKeepsEveryChipReachableWhenAllOfThemShow() => RunInHeadlessSession(async () =>
    {
        // Fresh install (no model) + a failed scheduled job + voice status + armed exit is the widest
        // the header ever gets, at the smallest window the shell allows.
        using var shell = CreateFullShell(modelConfiguration: new UnconfiguredModelConfigurationAdmin(), jobQueue: new FailedReportJobQueue());
        var window = new MainWindow { DataContext = shell, Width = 860, Height = 660 };
        window.Show();
        await shell.InitializeAsync();
        await WaitUntilAsync(() => shell.HasFailedJobs && shell.NeedsModelSetup);
        shell.RequestExitCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        var exit = ButtonByText(window, "确认退出");
        var failedJobs = window.GetVisualDescendants().OfType<Button>()
            .Single(button => AutomationProperties.GetName(button) == "有后台任务失败，前往本地诊断");
        Assert.True(failedJobs.IsEffectivelyVisible);
        Assert.True(ButtonByText(window, "未配置模型").IsEffectivelyVisible);

        var client = window.ClientSize;
        foreach (var button in new[] { exit, failedJobs })
        {
            var right = button.TranslatePoint(new Point(button.Bounds.Width, 0), window)!.Value.X;
            Assert.True(right <= client.Width, $"「{button.Content}」被挤出窗口（右缘 {right:F0}，窗口 {client.Width:F0}）");
        }

        // The brand tagline yields instead of painting underneath the first chip.
        var tagline = window.GetVisualDescendants().OfType<TextBlock>()
            .Single(block => block.Text == "个人活动追踪 · 默认仅在本机处理");
        var taglineRight = tagline.TranslatePoint(new Point(tagline.Bounds.Width, 0), window)!.Value.X;
        var firstChipLeft = failedJobs.TranslatePoint(new Point(0, 0), window)!.Value.X;
        Assert.True(taglineRight <= firstChipLeft + 0.5, $"副标题右缘 {taglineRight:F0} 与首个芯片左缘 {firstChipLeft:F0} 重叠");
        Assert.True(tagline.TextLayout.TextLines[0].HasCollapsed, "空间不足时副标题应以省略号收尾");
        window.Close();
    });

    // ----------------------------------------------------------- accessibility

    [Fact]
    public Task E2E_EveryVisibleControlHasAnAccessibleName() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateFullShell();
        var window = new MainWindow { DataContext = shell, Width = 1240, Height = 800 };
        window.Show();
        await shell.InitializeAsync();

        foreach (var header in AllSectionHeaders)
        {
            ClickTab(window, header);
            var section = Array.IndexOf(AllSectionHeaders, header);
            await WaitUntilAsync(() => window.GetVisualDescendants().OfType<TabControl>().Single().SelectedIndex == section);
            Dispatcher.UIThread.RunJobs();

            foreach (var control in VisibleControls(window))
            {
                if (control is not (Button or ToggleSwitch or CheckBox or ComboBox or TextBox or DatePicker or NumericUpDown or ListBox))
                {
                    continue;
                }

                // The peer is what Narrator / VoiceOver ask; a TextBlock child does not count as a name.
                var name = ControlAutomationPeer.CreatePeerForElement(control)?.GetName();
                Assert.False(
                    string.IsNullOrWhiteSpace(name),
                    $"「{header}」: {control.GetType().Name}（{AutomationProperties.GetName(control) ?? "未命名"}）没有无障碍名称");
            }
        }

        // Named here because they are announced out of any page context.
        ClickTab(window, "隐私与控制");
        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<NumericUpDown>().Any(spinner => spinner.IsEffectivelyVisible));
        var spinners = window.GetVisualDescendants().OfType<NumericUpDown>().Where(spinner => spinner.IsEffectivelyVisible).ToArray();
        Assert.Equal(2, spinners.Length);
        foreach (var spinner in spinners)
        {
            var name = AutomationProperties.GetName(spinner);
            var editor = spinner.GetVisualDescendants().OfType<TextBox>().Single();
            Assert.Equal(name, ControlAutomationPeer.CreatePeerForElement(editor)?.GetName());
            Assert.Contains(spinner.GetVisualDescendants().OfType<RepeatButton>(), button => ControlAutomationPeer.CreatePeerForElement(button)?.GetName() == "增加");
            Assert.Contains(spinner.GetVisualDescendants().OfType<RepeatButton>(), button => ControlAutomationPeer.CreatePeerForElement(button)?.GetName() == "减少");
        }

        ClickTab(window, "时间线");
        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<ListBox>().Any(list => AutomationProperties.GetName(list) == "活动记录列表"));
        window.Close();
    });

    [Fact]
    public Task E2E_ShortcutHelpKeepsTheKeyboardInsideAndGivesItBack() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateFullShell();
        var window = new MainWindow { DataContext = shell, Width = 1240, Height = 800 };
        window.Show();
        await shell.InitializeAsync();
        window.Activate();
        await WaitUntilAsync(() => HasTextBox(window, "搜索应用、标题或正文"));

        var searchBox = TextBoxByName(window, "搜索应用、标题或正文");
        searchBox.Focus();
        var help = Assert.IsType<Border>(ByAutomationName<Control>(window, "键盘快捷键帮助"));

        window.KeyPress(Key.F1, RawInputModifiers.None, PhysicalKey.F1, "F1");
        await WaitUntilAsync(() => shell.IsShortcutHelpVisible && FocusIsInside(window, help));

        // Before the focus scope existed every Tab landed on a header button behind the scrim.
        for (var i = 0; i < 6; i++)
        {
            window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, "\t");
            Assert.True(FocusIsInside(window, help), $"第 {i + 1} 次 Tab 离开了快捷键帮助层");
        }

        for (var i = 0; i < 6; i++)
        {
            window.KeyPress(Key.Tab, RawInputModifiers.Shift, PhysicalKey.Tab, "\t");
            Assert.True(FocusIsInside(window, help), $"第 {i + 1} 次 Shift+Tab 离开了快捷键帮助层");
        }

        Assert.True(ByAutomationName<Button>(window, "关闭快捷键帮助")!.IsEffectivelyVisible);
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "Escape");
        await WaitUntilAsync(() => !shell.IsShortcutHelpVisible);
        Assert.Same(searchBox, window.FocusManager?.GetFocusedElement());
        window.Close();
    });

    [Fact]
    public Task E2E_WindowShortcutsDoNotReachThePagesBehindAModalLayer() => RunInHeadlessSession(async () =>
    {
        var queue = new CountingReportJobQueue();
        using var shell = CreateFullShell(jobQueue: queue);
        var window = new MainWindow { DataContext = shell, Width = 1240, Height = 800 };
        window.Show();
        await shell.InitializeAsync();
        window.Activate();

        // Diagnostics is the page F5 refreshes; count the refreshes the queue actually receives.
        ClickTab(window, "本地诊断");
        await WaitUntilAsync(() => shell.SelectedSectionIndex == ShellSection.Diagnostics);
        await WaitUntilAsync(() => !shell.Diagnostics.IsLoading);
        Dispatcher.UIThread.RunJobs();
        var refreshes = queue.ListCalls;

        window.KeyPress(Key.F1, RawInputModifiers.None, PhysicalKey.F1, "F1");
        await WaitUntilAsync(() => shell.IsShortcutHelpVisible);
        Assert.True(shell.IsWindowModalOpen);
        Assert.False(shell.RefreshCurrentCommand.CanExecute(null));

        window.KeyPress(Key.D2, RawInputModifiers.Control, PhysicalKey.Digit2, "2");
        window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
        window.KeyPress(Key.F5, RawInputModifiers.None, PhysicalKey.F5, "F5");
        await Task.Delay(150);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(ShellSection.Diagnostics, shell.SelectedSectionIndex);
        Assert.Equal(refreshes, queue.ListCalls);
        Assert.True(shell.IsShortcutHelpVisible);

        // F1 still closes the sheet, and the shortcuts work again straight away.
        window.KeyPress(Key.F1, RawInputModifiers.None, PhysicalKey.F1, "F1");
        await WaitUntilAsync(() => !shell.IsShortcutHelpVisible);
        Assert.False(shell.IsWindowModalOpen);
        Assert.True(shell.RefreshCurrentCommand.CanExecute(null));
        window.KeyPress(Key.D8, RawInputModifiers.Control, PhysicalKey.Digit8, "8");
        await WaitUntilAsync(() => shell.SelectedSectionIndex == ShellSection.Diagnostics);
        window.KeyPress(Key.F5, RawInputModifiers.None, PhysicalKey.F5, "F5");
        await WaitUntilAsync(() => queue.ListCalls > refreshes);
        window.Close();
    });

    [Fact]
    public Task E2E_WindowShortcutsStayInertWhileTheFirstRunWizardIsOpen() => RunInHeadlessSession(async () =>
    {
        var clock = new SystemClock();
        var coordinator = new FakeCaptureCoordinator();
        var (onboarding, preferences, _) = CreateOnboarding(OnboardingState.NotStarted);
        using var shell = new ShellViewModel(
            new TimelineViewModel(new TimelineUseCase(new InMemoryEventRepository(), new FakeMediaStore(), clock)),
            new CaptureControlViewModel(new CaptureControlUseCase(coordinator, new FakeAutoStartService())),
            new DiagnosticsViewModel(new DiagnosticsUseCase(
                new ActionCapabilityProvider(), new FakeMaintenanceService(), coordinator, new TwentyJobsQueue())),
            new ReportsViewModel(
                new ReportUseCase(new FakeReportJobQueue(), new FakeReportRepository(), clock),
                TempArtifactDirectory.CreatePath("e2e-onboarding-shortcuts")),
            preferences: preferences,
            onboarding: onboarding);
        var window = new MainWindow { DataContext = shell, Width = 1240, Height = 800 };
        window.Show();
        await shell.InitializeAsync();
        window.Activate();
        await WaitUntilAsync(() => shell.IsOnboardingVisible);

        window.KeyPress(Key.D3, RawInputModifiers.Control, PhysicalKey.Digit3, "3");
        window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
        window.KeyPress(Key.F5, RawInputModifiers.None, PhysicalKey.F5, "F5");
        window.KeyPress(Key.F1, RawInputModifiers.None, PhysicalKey.F1, "F1");
        await Task.Delay(150);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(ShellSection.Timeline, shell.SelectedSectionIndex);
        Assert.False(shell.IsShortcutHelpVisible);
        Assert.True(shell.IsOnboardingVisible);

        // Leaving the wizard releases them.
        ClickControl(window, "跳过首启设置");
        await WaitUntilAsync(() => !shell.IsOnboardingVisible);
        Assert.False(shell.IsWindowModalOpen);
        window.KeyPress(Key.F1, RawInputModifiers.None, PhysicalKey.F1, "F1");
        await WaitUntilAsync(() => shell.IsShortcutHelpVisible);
        window.Close();
    });

    // ----------------------------------------------------------------- typography

    [Fact]
    public Task E2E_TextFollowsTheTokenTypeScaleOnEveryTab() => RunInHeadlessSession(async () =>
    {
        double[] scale =
        [
            DesignTokens.FontSize.Caption, DesignTokens.FontSize.Body, DesignTokens.FontSize.Label,
            DesignTokens.FontSize.Title, DesignTokens.FontSize.Brand, DesignTokens.FontSize.Page, DesignTokens.FontSize.Document,
        ];

        using var shell = CreateFullShell();
        var window = new MainWindow { DataContext = shell, Width = 1240, Height = 800 };
        window.Show();
        await shell.InitializeAsync();

        foreach (var header in AllSectionHeaders)
        {
            ClickTab(window, header);
            var section = Array.IndexOf(AllSectionHeaders, header);
            await WaitUntilAsync(() => window.GetVisualDescendants().OfType<TabControl>().Single().SelectedIndex == section);
            Dispatcher.UIThread.RunJobs();

            foreach (var text in VisibleControls(window).OfType<TextBlock>())
            {
                // Markdown renders its own document styles.
                if (string.IsNullOrWhiteSpace(text.Text) || text.GetVisualAncestors().OfType<Markdown.Avalonia.MarkdownScrollViewer>().Any())
                {
                    continue;
                }

                Assert.Contains(text.FontSize, scale);
            }

            foreach (var button in VisibleControls(window).OfType<Button>())
            {
                Assert.True(
                    Math.Abs(button.FontSize - DesignTokens.FontSize.Body) < 0.01,
                    $"「{header}」: 按钮「{button.Content}」字号 {button.FontSize} 与其他按钮不一致");
            }
        }

        // A forgotten size used to be invisible: the control fell back to the theme default.
        ClickTab(window, "本地诊断");
        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<TextBlock>().Any(block => block.Text == "诊断导出（脱敏）"));
        var cardTitles = window.GetVisualDescendants().OfType<TextBlock>().Where(block => block.Classes.Contains("cardTitle")).ToArray();
        Assert.Equal(10, cardTitles.Length);
        Assert.All(cardTitles, title => Assert.True(Math.Abs(title.FontSize - DesignTokens.FontSize.Title) < 0.01, title.Text));
        window.Close();
    });

    // --------------------------------------------------------------------- flows

    [Fact]
    public Task E2E_UserTypesAQueryPressesEnterAndJumpsToTheEvidence() => RunInHeadlessSession(async () =>
    {
        var repository = new InMemoryEventRepository();
        var clock = new SystemClock();
        var timestamp = ((IClock)clock).Now();
        repository.Events.Add(CreateEvent("cited", timestamp));
        repository.Events.Add(CreateEvent("other", timestamp));
        var evidence = new EvidenceReference(
            "E1", "cited", timestamp.LocalDate, timestamp.OccurredAtUtc, "TestApp", "Synthetic test event",
            "结构化证据摘录", false, "keyword+vector", 0.5);
        using var shell = CreateFullShell(repository: repository, evidenceSearch: new FakeEvidenceSearch(evidence));
        var window = new MainWindow { DataContext = shell, Width = 1240, Height = 800 };
        window.Show();
        await shell.InitializeAsync();
        window.Activate();

        // Ctrl+F switches the page and leaves the caret in the query box, so typing works at once.
        window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
        await WaitUntilAsync(() => shell.SelectedSectionIndex == ShellSection.Search && HasTextBox(window, "检索关键词或问题"));
        var queryBox = TextBoxByName(window, "检索关键词或问题");
        Assert.Same(queryBox, window.FocusManager?.GetFocusedElement());

        window.KeyTextInput("迁移");
        await WaitUntilAsync(() => shell.Search!.Query == "迁移");

        // Enter runs the same command as 「检索证据」.
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
        await WaitUntilAsync(() => shell.Search!.Evidence.Count == 1);
        await WaitUntilAsync(() => HasButton(window, "定位"));
        Assert.True(ByText(window, "暂无证据。先输入关键词检索，或放宽日期范围。") is { IsEffectivelyVisible: false });

        Click(window, "定位");
        await WaitUntilAsync(() => shell.Timeline.SelectedEvent?.Event.Id == "cited");
        Assert.Equal(ShellSection.Timeline, shell.SelectedSectionIndex);
        Assert.Contains("已定位", shell.Timeline.StatusMessage, StringComparison.Ordinal);
        window.Close();
    });

    [Fact]
    public Task E2E_SwitchingTabsWithUnsavedEditsIsInterceptedTwice() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateFullShell();
        var window = new MainWindow { DataContext = shell, Width = 1240, Height = 800 };
        window.Show();
        await shell.InitializeAsync();

        ClickTab(window, "隐私与控制");
        await WaitUntilAsync(() => shell.SelectedSectionIndex == ShellSection.Capture && HasTextBox(window, "应用与窗口黑名单关键字"));
        var blacklist = TextBoxByName(window, "应用与窗口黑名单关键字");
        blacklist.Focus();
        window.KeyTextInput("私人银行网银");
        // The editor commits when it loses focus, so leave it the way a user would.
        window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, "\t");
        await WaitUntilAsync(() => shell.Capture.HasUnsavedChanges);

        ClickTab(window, "时间线");
        await WaitUntilAsync(() => shell.IsSectionSwitchWarningVisible);
        Assert.Equal(ShellSection.Capture, shell.SelectedSectionIndex);

        // The strip must bounce back too: it used to stay on the rejected tab, which made the
        // promised second click a no-op (no change event) and left every later click blocked.
        var tabControl = window.GetVisualDescendants().OfType<TabControl>().Single();
        Assert.Equal(ShellSection.Capture, tabControl.SelectedIndex);
        Assert.True(window.GetVisualDescendants().OfType<AiAssistant.Desktop.Views.Tabs.PrivacyCaptureTabView>().Single().IsEffectivelyVisible);

        var warning = ByAutomationName<Border>(window, "未保存修改提示")!;
        Assert.True(warning.IsEffectivelyVisible);
        var liveText = warning.GetVisualDescendants().OfType<TextBlock>().Single(block => block.Classes.Contains("liveError"));
        Assert.Contains("未保存", liveText.Text, StringComparison.Ordinal);
        Assert.Equal(AutomationLiveSetting.Assertive, AutomationProperties.GetLiveSetting(liveText));

        // The same destination a second time discards the edits.
        ClickTab(window, "时间线");
        await WaitUntilAsync(() => shell.SelectedSectionIndex == ShellSection.Timeline);
        Assert.False(shell.IsSectionSwitchWarningVisible);
        window.Close();
    });

    [Fact]
    public Task E2E_ExitNeedsASecondClick() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateFullShell();
        var exited = false;
        shell.ExitRequested += (_, _) => exited = true;
        var window = new MainWindow { DataContext = shell, Width = 1240, Height = 800 };
        window.Show();
        await shell.InitializeAsync();

        var exit = ButtonByText(window, "退出");
        Click(window, "退出");
        await WaitUntilAsync(() => shell.IsExitArmed);
        Assert.False(exited);
        Assert.Equal("确认退出", exit.Content);
        Assert.Contains("armed", exit.Classes);

        Click(window, "确认退出");
        await WaitUntilAsync(() => exited);
        Assert.True(shell.IsExitRequested);
        Assert.False(shell.IsExitArmed);
        window.Close();
    });

    [Fact]
    public Task E2E_FirstRunWizardCanBeSkippedAndReopened() => RunInHeadlessSession(async () =>
    {
        var clock = new SystemClock();
        var coordinator = new FakeCaptureCoordinator();
        var (onboarding, preferences, _) = CreateOnboarding(OnboardingState.NotStarted);
        using var shell = new ShellViewModel(
            new TimelineViewModel(new TimelineUseCase(new InMemoryEventRepository(), new FakeMediaStore(), clock)),
            new CaptureControlViewModel(new CaptureControlUseCase(coordinator, new FakeAutoStartService())),
            new DiagnosticsViewModel(new DiagnosticsUseCase(
                new ActionCapabilityProvider(), new FakeMaintenanceService(), coordinator, new TwentyJobsQueue())),
            new ReportsViewModel(
                new ReportUseCase(new FakeReportJobQueue(), new FakeReportRepository(), clock),
                TempArtifactDirectory.CreatePath("e2e-onboarding")),
            preferences: preferences,
            onboarding: onboarding);
        var window = new MainWindow { DataContext = shell, Width = 860, Height = 660 };
        window.Show();
        await shell.InitializeAsync();

        var wizard = Assert.IsType<Grid>(ByAutomationName<Control>(window, "首启设置向导"));
        await WaitUntilAsync(() => shell.IsOnboardingVisible && FocusIsInside(window, wizard));
        for (var i = 0; i < 8; i++)
        {
            window.KeyPress(Key.Tab, RawInputModifiers.Shift, PhysicalKey.Tab, "\t");
            Assert.True(FocusIsInside(window, wizard), $"第 {i + 1} 次 Shift+Tab 逃出了首启向导");
        }

        ClickControl(window, "跳过首启设置");
        await WaitUntilAsync(() => !shell.IsOnboardingVisible);
        Assert.True(shell.ShowOnboardingHint);
        Assert.True(ByAutomationName<Border>(window, "首启设置未完成")!.IsEffectivelyVisible);

        ClickControl(window, "继续首启设置");
        await WaitUntilAsync(() => shell.IsOnboardingVisible && FocusIsInside(window, wizard));
        Assert.False(ByAutomationName<Border>(window, "首启设置未完成")!.IsEffectivelyVisible);
        window.Close();
    });

    [Fact]
    public Task E2E_DeepLinksLandOnTheirSections() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateFullShell(
            repository: new InMemoryEventRepository(),
            modelConfiguration: new UnconfiguredModelConfigurationAdmin(),
            jobQueue: new FailedReportJobQueue());
        var window = new MainWindow { DataContext = shell, Width = 1240, Height = 800 };
        window.Show();
        await shell.InitializeAsync();
        await WaitUntilAsync(() => shell.NeedsModelSetup && shell.HasFailedJobs);

        // Empty timeline: the only way out of "no data" is configuring a model.
        ClickControl(window, "配置模型端点");
        await WaitUntilAsync(() => shell.SelectedSectionIndex == ShellSection.Settings);

        // Header chips announce a problem and lead to the page that solves it.
        ClickControl(window, "有后台任务失败，前往本地诊断");
        await WaitUntilAsync(() => shell.SelectedSectionIndex == ShellSection.Diagnostics);

        ClickControl(window, "前往设置配置模型");
        await WaitUntilAsync(() => shell.SelectedSectionIndex == ShellSection.Settings);

        ClickControl(window, "未配置模型，前往本地诊断配置");
        await WaitUntilAsync(() => shell.SelectedSectionIndex == ShellSection.Settings);

        // The settings page's own shortcuts each open the section they name.
        foreach (var (name, section) in new[]
        {
            ("打开采集与隐私设置", ShellSection.Capture),
            ("打开语音设置", ShellSection.Voice),
            ("打开数据与导出设置", ShellSection.Data),
            ("打开日报与模板设置", ShellSection.Reports),
            ("打开本地诊断", ShellSection.Diagnostics),
            ("打开会议页", ShellSection.Meetings),
        })
        {
            ClickTab(window, "设置");
            await WaitUntilAsync(() => shell.SelectedSectionIndex == ShellSection.Settings);
            ClickControl(window, name);
            await WaitUntilAsync(() => shell.SelectedSectionIndex == section);
        }

        window.Close();
    });

    [Fact]
    public Task E2E_ThemeToggleRestylesTheWindow() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateFullShell();
        var window = new MainWindow { DataContext = shell, Width = 1240, Height = 800 };
        window.Show();
        await shell.InitializeAsync();

        // The host applies the requested variant; mirror that so the test exercises the real wiring.
        var app = Avalonia.Application.Current!;
        shell.ThemeVariantChanged += variant => app.RequestedThemeVariant = variant;
        var badge = window.GetVisualDescendants().OfType<TextBlock>().Single(block => AutomationProperties.GetName(block) == "数据边界状态");
        var before = Assert.IsAssignableFrom<ISolidColorBrush>(badge.Foreground).Color;

        try
        {
            Click(window, "深色模式");
            await WaitUntilAsync(() => app.RequestedThemeVariant == ThemeVariant.Dark);

            Assert.Equal("浅色模式", shell.ThemeToggleText);
            Assert.Equal("浅色模式", ButtonByText(window, "浅色模式").Content);
            var dark = Assert.IsAssignableFrom<ISolidColorBrush>(ShellTheme.BuildThemeDictionary(isDark: true)["HeaderBadgeForegroundBrush"]).Color;
            Assert.Equal(dark, Assert.IsAssignableFrom<ISolidColorBrush>(badge.Foreground).Color);
            Assert.NotEqual(before, dark);

            Click(window, "浅色模式");
            await WaitUntilAsync(() => app.RequestedThemeVariant == ThemeVariant.Light);
            Assert.Equal(before, Assert.IsAssignableFrom<ISolidColorBrush>(badge.Foreground).Color);
        }
        finally
        {
            app.RequestedThemeVariant = ThemeVariant.Light;
        }

        window.Close();
    });

    [Fact]
    public Task E2E_SettingsFailuresAreReportedOnTheSettingsPage() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateFullShell(mcp: new FailingMcpControl());
        var window = new MainWindow { DataContext = shell, Width = 1240, Height = 800 };
        window.Show();
        await shell.InitializeAsync();

        ClickTab(window, "设置");
        await WaitUntilAsync(() => shell.SelectedSectionIndex == ShellSection.Settings && HasButton(window, "显示令牌"));
        await ScrollIntoViewAndClick(window, "显示令牌");
        await WaitUntilAsync(() => shell.Settings.HasError);

        // The reason sits on the page with the button that produced it; the diagnostics page is not
        // involved any more (it used to be the only place this message was displayed).
        var banner = ByAutomationName<Border>(window, "设置操作失败")!;
        Assert.True(banner.IsEffectivelyVisible);
        var message = banner.GetVisualDescendants().OfType<TextBlock>().Single(block => block.Classes.Contains("liveError"));
        Assert.Contains("无法读取本地 MCP 令牌", message.Text, StringComparison.Ordinal);
        Assert.Equal(AutomationLiveSetting.Assertive, AutomationProperties.GetLiveSetting(message));
        Assert.False(shell.Diagnostics.HasError);
        window.Close();
    });

    [Fact]
    public Task E2E_UnsavedModelEditsAreGuardedWhenLeavingTheSettingsPage() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateFullShell();
        var window = new MainWindow { DataContext = shell, Width = 1240, Height = 800 };
        window.Show();
        await shell.InitializeAsync();

        ClickTab(window, "设置");
        await WaitUntilAsync(() => shell.SelectedSectionIndex == ShellSection.Settings && HasTextBox(window, "对话模型名"));
        var modelName = TextBoxByName(window, "对话模型名");
        modelName.Focus();
        window.KeyTextInput("-edited");
        window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, "\t");
        await WaitUntilAsync(() => shell.Settings.HasUnsavedChanges);

        ClickTab(window, "时间线");
        await WaitUntilAsync(() => shell.IsSectionSwitchWarningVisible);
        Assert.Equal(ShellSection.Settings, shell.SelectedSectionIndex);
        Assert.Contains("「设置」有未保存的修改", shell.SectionSwitchWarning, StringComparison.Ordinal);

        ClickTab(window, "时间线");
        await WaitUntilAsync(() => shell.SelectedSectionIndex == ShellSection.Timeline);
        window.Close();
    });

    [Fact]
    public Task E2E_RangeReportLeadsToModelSettingsFromTheSplitView() => RunInHeadlessSession(async () =>
    {
        // The range body is its own view now; its 「配置模型」 button still has to reach the shell.
        var clock = new SystemClock();
        var today = DateOnly.FromDateTime(DateTime.Today);
        var payload = new RangeReport(
            today.AddDays(-6), today, "# 区间报告", "{}", [], "none", Degraded: true, DegradedReason: "model-unavailable");
        var reports = new ReportsViewModel(
            new ReportUseCase(new FakeReportJobQueue(), new FakeReportRepository(), clock),
            TempArtifactDirectory.CreatePath("e2e-range-deeplink"),
            clock,
            range: new RangeReportUseCase(new FakeRangeReportService(payload), clock, history: new FakeRangeReportRepository()));
        using var shell = CreateFullShell(
            modelConfiguration: new UnconfiguredModelConfigurationAdmin(),
            reports: reports);
        var window = new MainWindow { DataContext = shell, Width = 1240, Height = 800 };
        window.Show();
        await shell.InitializeAsync();

        ClickTab(window, "日报/周报");
        await WaitUntilAsync(() => shell.SelectedSectionIndex == ShellSection.Reports && HasButton(window, "区间"));
        Click(window, "区间");
        await WaitUntilAsync(() => reports.IsRangeView);
        reports.RangeFromDate = new DateTimeOffset(DateTime.Today.AddDays(-6));
        reports.RangeToDate = new DateTimeOffset(DateTime.Today);
        Click(window, "生成");
        await WaitUntilAsync(() => reports.IsRangeReportDegraded);

        await ScrollIntoViewAndClickNamed(window, "配置模型以生成叙述总结");
        await WaitUntilAsync(() => shell.SelectedSectionIndex == ShellSection.Settings);
        window.Close();
    });

    [Fact]
    public Task E2E_ReportMarkdownFollowsTheTokenTypeScale() => RunInHeadlessSession(async () =>
    {
        // Markdown.Avalonia ships its own type scale (14px body, 44.8px H1) bound to the control
        // library's resources. The report views append our token-based overrides to that theme.
        var clock = new SystemClock();
        var repository = new FakeReportRepository();
        await repository.AppendAsync(
            DateOnly.FromDateTime(DateTime.Today),
            "# 今日日报\n\n## 概览\n\n### 成果\n\n正文一段。\n\n- 列表项\n\n| 列A | 列B |\n|---|---|\n| 1 | 2 |\n\n```csharp\nvar x = 1;\n```\n",
            "{}",
            "gemma4:12b",
            ModelEndpointTier.LocalOffline,
            false,
            ReportTriggerSource.Manual,
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        var reports = new ReportsViewModel(
            new ReportUseCase(new FakeReportJobQueue(), repository, clock),
            TempArtifactDirectory.CreatePath("e2e-markdown-scale"));
        using var shell = CreateFullShell(reports: reports);
        var window = new MainWindow { DataContext = shell, Width = 1240, Height = 800 };
        window.Show();
        await shell.InitializeAsync();
        ClickTab(window, "日报/周报");
        await WaitUntilAsync(() => shell.SelectedSectionIndex == ShellSection.Reports
            && window.GetVisualDescendants().OfType<Control>().Any(control => control.Classes.Contains("Heading1")));

        double SizeOf(string className) => window.GetVisualDescendants().OfType<Control>()
            .Where(control => control.GetType().Name == "CTextBlock" && control.Classes.Contains(className))
            .Select(control => (double)control.GetType().GetProperty("FontSize")!.GetValue(control)!)
            .Distinct()
            .Single();

        Assert.Equal(DesignTokens.FontSize.Document, SizeOf("Heading1"));
        Assert.Equal(DesignTokens.FontSize.Page, SizeOf("Heading2"));
        Assert.Equal(DesignTokens.FontSize.Brand, SizeOf("Heading3"));
        Assert.Equal(DesignTokens.FontSize.Body, SizeOf("Paragraph"));
        Assert.Equal(DesignTokens.FontSize.Body, SizeOf("ListMarker"));

        // Table cells carry no class of their own; they sit below the Table border.
        var tableText = window.GetVisualDescendants().OfType<Control>()
            .Where(control => control.GetType().Name == "CTextBlock"
                && control.GetVisualAncestors().OfType<Border>().Any(border => border.Classes.Contains("Table")))
            .Select(control => (double)control.GetType().GetProperty("FontSize")!.GetValue(control)!)
            .ToArray();
        Assert.NotEmpty(tableText);
        Assert.All(tableText, size => Assert.Equal(DesignTokens.FontSize.Body, size));

        var code = window.GetVisualDescendants().OfType<Control>().Single(control => control.GetType().Name == "TextEditor");
        Assert.Equal(DesignTokens.FontSize.Body, (double)code.GetType().GetProperty("FontSize")!.GetValue(code)!);
        // The library pins its own monospace stack on the editor control itself; the area that
        // actually draws the code carries the app's token. FontFamily normalises its source string,
        // so compare the family names it resolves to.
        var codeArea = window.GetVisualDescendants().OfType<Control>().Single(control => control.GetType().Name == "TextArea");
        var codeFont = Assert.IsType<FontFamily>(codeArea.GetType().GetProperty("FontFamily")!.GetValue(codeArea));
        Assert.Contains("Cascadia Mono", codeFont.FamilyNames);

        // Light and dark both keep an opaque text colour from the theme.
        var app = Avalonia.Application.Current!;
        try
        {
            foreach (var variant in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                app.RequestedThemeVariant = variant;
                Dispatcher.UIThread.RunJobs();
                var paragraph = window.GetVisualDescendants().OfType<Control>()
                    .First(control => control.GetType().Name == "CTextBlock" && control.Classes.Contains("Paragraph"));
                var ink = Assert.IsAssignableFrom<ISolidColorBrush>(paragraph.GetType().GetProperty("Foreground")!.GetValue(paragraph));
                Assert.Equal(255, ink.Color.A);
            }
        }
        finally
        {
            app.RequestedThemeVariant = ThemeVariant.Light;
        }

        window.Close();
    });

    // -------------------------------------------------------------- error paths

    [Fact]
    public Task E2E_SearchFailuresAreAnnouncedAndRecover() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateFullShell(evidenceSearch: new ThrowingEvidenceSearch());
        var window = new MainWindow { DataContext = shell, Width = 1240, Height = 800 };
        window.Show();
        await shell.InitializeAsync();
        window.Activate();

        window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
        await WaitUntilAsync(() => HasTextBox(window, "检索关键词或问题"));

        // 1) Empty query: validation, nothing is sent to the backend.
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
        await WaitUntilAsync(() => shell.Search!.HasError);
        var validation = ErrorText(window);
        Assert.Equal("请输入要检索的关键词。", validation.Text);
        Assert.Equal(AutomationLiveSetting.Assertive, AutomationProperties.GetLiveSetting(validation));

        // 2) Backend failure: the real reason is shown, and the page stays usable.
        window.KeyTextInput("迁移");
        await WaitUntilAsync(() => shell.Search!.Query == "迁移");
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
        await WaitUntilAsync(() => shell.Search!.ErrorMessage.StartsWith("检索或生成失败", StringComparison.Ordinal));
        Assert.Contains("证据库不可用", ErrorText(window).Text, StringComparison.Ordinal);
        Assert.False(shell.Search!.IsBusy);
        Assert.True(ButtonByText(window, "检索证据").IsEnabled);

        // 3) A failed search leaves the evidence area in its empty state rather than stale cards.
        Assert.True(ByText(window, "暂无证据。先输入关键词检索，或放宽日期范围。")!.IsEffectivelyVisible);
        window.Close();
    });

    [Fact]
    public Task E2E_TimelineReadFailureShowsAnActionableBanner() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateFullShell(repository: new ReadFailingEventRepository(new InMemoryEventRepository()));
        var window = new MainWindow { DataContext = shell, Width = 1240, Height = 800 };
        window.Show();
        await shell.InitializeAsync();

        await WaitUntilAsync(() => shell.Timeline.HasError);
        var message = window.GetVisualDescendants().OfType<TextBlock>()
            .Single(block => block.IsEffectivelyVisible && block.Classes.Contains("liveError") && block.Text == shell.Timeline.ErrorMessage);
        Assert.Contains("时间线暂时不可用", message.Text, StringComparison.Ordinal);
        Assert.Equal(AutomationLiveSetting.Assertive, AutomationProperties.GetLiveSetting(message));

        var banner = message.GetVisualAncestors().OfType<Border>().First(border => border.Background is not null);
        var danger = Assert.IsAssignableFrom<ISolidColorBrush>(ShellTheme.BuildThemeDictionary(isDark: false)["DangerBackgroundBrush"]);
        Assert.Equal(danger.Color, Assert.IsAssignableFrom<ISolidColorBrush>(banner.Background).Color);

        // The error sits next to the filter controls, inside the sidebar card, not below the fold.
        var listBox = window.GetVisualDescendants().OfType<ListBox>().Single(list => AutomationProperties.GetName(list) == "活动记录列表");
        var bannerTop = banner.TranslatePoint(new Point(0, 0), window)!.Value.Y;
        Assert.True(bannerTop < listBox.TranslatePoint(new Point(0, 0), window)!.Value.Y);
        window.Close();
    });

    // ---------------------------------------------------------------- helpers

    private static IEnumerable<Control> VisibleControls(Window window) =>
        window.GetVisualDescendants().OfType<Control>()
            .Where(control => control.IsEffectivelyVisible && control.Bounds.Width > 0 && control.Bounds.Height > 0);

    private static T? ByAutomationName<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>()
            .FirstOrDefault(control => AutomationProperties.GetName(control) == name);

    private static TextBlock? ByText(Window window, string text) =>
        window.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(block => block.Text == text);

    private static string Describe(Control control) =>
        control switch
        {
            Button button => $"按钮「{button.Content}」",
            TextBlock text when !string.IsNullOrEmpty(text.Text) => $"文字「{text.Text}」",
            _ => $"{control.GetType().Name}「{AutomationProperties.GetName(control)}」",
        };

    private static void ClickTab(Window window, string header)
    {
        var tab = window.GetVisualDescendants().OfType<TabItem>().Single(item => Equals(item.Header, header));
        var point = tab.TranslatePoint(new Point(tab.Bounds.Width / 2, tab.Bounds.Height / 2), window);
        Assert.NotNull(point);
        window.MouseDown(point!.Value, MouseButton.Left);
        window.MouseUp(point!.Value, MouseButton.Left);
    }

    /// <summary>Scrolls the button into the viewport the way a user would before clicking it.</summary>
    private static async Task ScrollIntoViewAndClick(Window window, string buttonText)
    {
        await ScrollIntoView(window, ButtonByText(window, buttonText));
        Click(window, buttonText);
    }

    /// <summary>Same as <see cref="ScrollIntoViewAndClick(Window, string)"/>, addressed by accessible name.</summary>
    private static async Task ScrollIntoViewAndClickNamed(Window window, string automationName)
    {
        var button = window.GetVisualDescendants().OfType<Button>()
            .Single(candidate => AutomationProperties.GetName(candidate) == automationName);
        await ScrollIntoView(window, button);
        ClickControl(window, automationName);
    }

    private static async Task ScrollIntoView(Window window, Button button)
    {
        button.BringIntoView();
        await WaitUntilAsync(() =>
        {
            var center = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window);
            return center is { } point
                && point.Y >= 0 && point.Y <= window.ClientSize.Height
                && point.X >= 0 && point.X <= window.ClientSize.Width;
        });
    }

    private static bool FocusIsInside(Window window, Control layer) =>
        window.FocusManager?.GetFocusedElement() is Control focused
        && (focused == layer || layer.GetVisualDescendants().Contains(focused));

    private static TextBlock ErrorText(Window window) =>
        window.GetVisualDescendants().OfType<TextBlock>()
            .Single(block => block.IsEffectivelyVisible && block.Classes.Contains("liveError"));

    private sealed record FullShellOptions(IEventRepository Repository, IEvidenceSearch EvidenceSearch, IModelConfigurationAdmin ModelConfiguration, IReportJobQueue JobQueue);

    /// <summary>
    /// Shell with every optional section present and populated: all nine tabs render the same content a
    /// long-running install shows (events, a report version, a voice command, model + MCP settings).
    /// </summary>
    private static ShellViewModel CreateFullShell(
        IEventRepository? repository = null,
        IEvidenceSearch? evidenceSearch = null,
        IModelConfigurationAdmin? modelConfiguration = null,
        IReportJobQueue? jobQueue = null,
        ILocalMcpControl? mcp = null,
        ReportsViewModel? reports = null)
    {
        var clock = new SystemClock();
        var coordinator = new FakeCaptureCoordinator();
        var preferences = new FakeUserPreferencesAdmin();
        var options = new FullShellOptions(
            repository ?? new InMemoryEventRepository(),
            evidenceSearch ?? new FakeEvidenceSearch(CreateEvidence(clock)),
            modelConfiguration ?? new ConfiguredModelsAdmin(),
            jobQueue ?? new TwentyJobsQueue());

        var noonLocal = DateTime.Today.AddHours(12);
        for (var i = 0; i < 12 && repository is null; i++)
        {
            var local = noonLocal.AddMinutes(i);
            ((InMemoryEventRepository)options.Repository).Events.Add(CreateEvent(
                $"e2e-{i}",
                OccurredTimestamp.FromInstant(
                    new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local)),
                    TimeZoneInfo.Local),
                i % 3 == 0 ? $"content-{i}" : null));
        }

        var reportRepository = new FakeReportRepository();
        reportRepository.AppendAsync(
            DateOnly.FromDateTime(DateTime.Today),
            "# 今日日报\n\n## 关键成果\n- 完成迁移 [E1]\n- 未引用结论",
            """
            {"Standup":{"Yesterday":"完成模型网关","Today":"接入日报面板","Blockers":[]},
             "Evidence":[{"Number":1,"EventId":"e2e-1","LocalDate":"2026-11-20","LocalTime":"09:15","AppName":"Rider","Title":"Main.cs","Summary":"完成迁移"}],
             "Citations":[{"Section":"highlights","Index":0,"Claim":"完成迁移","EvidenceNumbers":[1]},
                          {"Section":"highlights","Index":1,"Claim":"未引用结论","EvidenceNumbers":[]}]}
            """,
            "gemma4:12b",
            ModelEndpointTier.LocalOffline,
            false,
            ReportTriggerSource.Manual,
            DateTimeOffset.UtcNow,
            CancellationToken.None).GetAwaiter().GetResult();

        var voiceLog = new FakeVoiceCommandLog();
        voiceLog.Records.Add(new VoiceCommandLogRecord(
            "e2e-cmd", DateTimeOffset.UtcNow, "你好时光，帮我生成一下今天的日报", "生成日报", "GenerateReport", "{}",
            ModelEndpointTier.LocalOffline, null, null));

        return new ShellViewModel(
            new TimelineViewModel(new TimelineUseCase(options.Repository, new FakeMediaStore(), clock)),
            new CaptureControlViewModel(
                new CaptureControlUseCase(coordinator, new FakeAutoStartService()), new FakePrivacyChannelControl(), preferences),
            new DiagnosticsViewModel(
                new DiagnosticsUseCase(
                    new ActionCapabilityProvider(), new FakeMaintenanceService(), coordinator, options.JobQueue)),
            reports ?? new ReportsViewModel(
                new ReportUseCase(new FakeReportJobQueue(), reportRepository, clock),
                TempArtifactDirectory.CreatePath("e2e-shell")),
            voice: new VoiceControlViewModel(
                new FakeVoiceSession(), voiceLog, new FakeCommandAudioPlayer(), preferences),
            search: new SearchViewModel(
                new EvidenceSearchUseCase(options.EvidenceSearch, new FakeAnswerer(), clock),
                TempArtifactDirectory.CreatePath("e2e-shell-search"),
                clock),
            data: new DataManagementViewModel(
                new FakeDataDeletionService(),
                maintenance: new FakeMaintenanceService(),
                retention: new RecordingRetentionService(),
                retentionSettings: new RetentionSettingsUseCase(
                    new RecordingRetentionSettingsStore(RetentionSettings.Default))),
            meetings: new MeetingsViewModel(new FakeMeetingReviewService(), clock),
            settings: new SettingsViewModel(
                mcp: mcp ?? new ConfiguredMcpControl(),
                modelConfiguration: options.ModelConfiguration,
                userPreferences: preferences));
    }

    private static EvidenceReference CreateEvidence(IClock clock)
    {
        var now = clock.Now();
        return new EvidenceReference(
            "E1", "cited", now.LocalDate, now.OccurredAtUtc, "TestApp", "Synthetic test event",
            "结构化证据摘录", false, "keyword+vector", 0.5);
    }

    /// <summary>Completed jobs plus a counter, so a test can tell whether a refresh really ran.</summary>
    private sealed class CountingReportJobQueue : IReportJobQueue
    {
        public int ListCalls { get; private set; }

        public Task<EnqueueResult> EnqueueAsync(ReportJobRequest request, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<int> RecoverInterruptedJobsAsync(CancellationToken ct) => Task.FromResult(0);

        public Task<ReportJob?> ClaimNextPendingAsync(CancellationToken ct) => Task.FromResult<ReportJob?>(null);

        public Task<IReadOnlyList<ReportJob>> ListRecentJobsAsync(int limit, CancellationToken ct)
        {
            ListCalls++;
            return Task.FromResult<IReadOnlyList<ReportJob>>([]);
        }

        public Task UpdateAsync(ReportJob job, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FailedReportJobQueue : IReportJobQueue
    {
        public Task<EnqueueResult> EnqueueAsync(ReportJobRequest request, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<int> RecoverInterruptedJobsAsync(CancellationToken ct) => Task.FromResult(0);

        public Task<ReportJob?> ClaimNextPendingAsync(CancellationToken ct) => Task.FromResult<ReportJob?>(null);

        public Task<IReadOnlyList<ReportJob>> ListRecentJobsAsync(int limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReportJob>>(
            [
                new ReportJob("failed-1", new DateOnly(2026, 12, 10), ReportTriggerSource.ScheduledDaily, false,
                    DateTimeOffset.UtcNow, ReportJobStatus.Failed),
            ]);

        public Task UpdateAsync(ReportJob job, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>Simulates a storage layer that rejects every read (permissions, corruption, lock).</summary>
    private sealed class ReadFailingEventRepository(IEventRepository inner) : IEventRepository
    {
        private static IOException Unavailable() => new("证据库不可用");

        public Task AppendBatchAsync(IReadOnlyList<ActivityEvent> events, CancellationToken ct) =>
            inner.AppendBatchAsync(events, ct);

        public Task AppendWithMediaBatchAsync(IReadOnlyList<EventWithMediaWrite> items, CancellationToken ct) =>
            inner.AppendWithMediaBatchAsync(items, ct);

        public IAsyncEnumerable<ActivityEvent> QueryAsync(EventQuery query, CancellationToken ct) =>
            throw Unavailable();

        public Task<ActivityEvent?> GetByIdAsync(string eventId, CancellationToken ct) => throw Unavailable();

        public Task<IReadOnlyList<DateOnly>> ListActiveDatesAsync(CancellationToken ct) => throw Unavailable();

        public Task<bool> DeleteEventAsync(string eventId, CancellationToken ct) => inner.DeleteEventAsync(eventId, ct);

        public Task<int> PurgeDateAsync(DateOnly localDate, CancellationToken ct) => inner.PurgeDateAsync(localDate, ct);
    }

    /// <summary>Local MCP control whose secrets cannot be read, e.g. a locked system keychain.</summary>
    private sealed class FailingMcpControl : ILocalMcpControl
    {
        public LocalMcpSnapshot GetSnapshot() => LocalMcpSnapshot.Disabled;

        public Task<string> RevealTokenAsync(CancellationToken ct) => throw new IOException("keychain locked");

        public Task<string> RotateTokenAsync(CancellationToken ct) => throw new IOException("keychain locked");

        public Task SetEnabledAsync(bool enabled, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class ThrowingEvidenceSearch : IEvidenceSearch
    {
        public Task<SearchQueryResult> SearchAsync(string query, DateOnly fromDate, DateOnly toDate, CancellationToken ct) =>
            throw new IOException("证据库不可用");
    }
}
