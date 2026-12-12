using AiAssistant.Application.Ports;
using AiAssistant.Application.UseCases;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using AiAssistant.Desktop.Services;
using AiAssistant.Desktop.ViewModels;
using AiAssistant.Desktop.Views;
using AiAssistant.Desktop.Views.Settings;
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
        "时间线", "检索与问答", "日报与周报", "会议",
    ];

    private static readonly Type[] WorkspaceViews =
    [
        typeof(Views.Workspaces.TimelineView),
        typeof(Views.Workspaces.SearchView),
        typeof(Views.Workspaces.ReportsView),
        typeof(Views.Workspaces.MeetingsView),
    ];

    // ---------------------------------------------------------------- layout

    [Fact]
    public Task E2E_EveryWorkspaceFitsTheWindowAtMinimumAndDefaultSize() => RunInHeadlessSession(async () =>
    {
        foreach (var (width, height) in new[] { (860, 660), (1240, 800) })
        {
            using var shell = CreateFullShell();
            var window = new MainWindow { DataContext = shell, Width = width, Height = height };
            window.Show();
            await shell.InitializeAsync();

            for (var index = 0; index < WorkspaceViews.Length; index++)
            {
                var header = AllSectionHeaders[index];
                shell.SelectedWorkspaceIndex = index;
                await WaitUntilAsync(() => window.GetVisualDescendants().Any(
                    visual => visual.GetType() == WorkspaceViews[index]));
                Dispatcher.UIThread.RunJobs();

                AssertNoHorizontalOverflow(window, $"{width}px 「{header}」");
            }

            window.Close();
        }
    });

    private static void AssertNoHorizontalOverflow(Window window, string label)
    {
        var client = window.ClientSize;
        foreach (var control in VisibleControls(window))
        {
            if (control is ScrollBar or ScrollViewer or Border or Panel or Popup or DatePickerPresenter or Avalonia.Controls.Shapes.Path or Viewbox
                || control.GetVisualAncestors().OfType<Viewbox>().Any())
            {
                continue;
            }

            var origin = control.TranslatePoint(new Point(0, 0), window);
            Assert.True(origin is not null, $"{label}: {control.GetType().Name} 无法定位");
            var right = origin!.Value.X + control.Bounds.Width;
            Assert.True(
                right <= client.Width + 0.5 && origin.Value.X >= -0.5,
                $"{label}: {Describe(control)} 横向超出窗口（x={origin.Value.X:F0}..{right:F0}，窗口 {client.Width:F0}）");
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
                $"{label}: 文字「{text.Text}」被裁剪（需要 {wanted:F0}px，实际 {text.Bounds.Width:F0}px）");
        }
    }

    [Fact]
    public Task E2E_StatusBarKeepsEveryAmbientStatusReachableAtMinimumSize() => RunInHeadlessSession(async () =>
    {
        // Fresh install (no model) + a failed scheduled job is the widest the status bar ever gets,
        // at the smallest window the shell allows.
        using var shell = CreateFullShell(modelConfiguration: new UnconfiguredModelConfigurationAdmin(), jobQueue: new FailedReportJobQueue());
        var window = new MainWindow { DataContext = shell, Width = 860, Height = 660 };
        window.Show();
        await shell.InitializeAsync();
        await WaitUntilAsync(() => shell.HasFailedJobs && shell.NeedsModelSetup);
        Dispatcher.UIThread.RunJobs();

        var failedJobs = window.GetVisualDescendants().OfType<Button>()
            .Single(button => AutomationProperties.GetName(button) == "有后台任务失败，前往诊断");
        var modelSetup = window.GetVisualDescendants().OfType<Button>()
            .Single(button => AutomationProperties.GetName(button) == "未配置模型，前往设置");
        Assert.True(failedJobs.IsEffectivelyVisible);
        Assert.True(modelSetup.IsEffectivelyVisible);

        var client = window.ClientSize;
        foreach (var button in new[] { failedJobs, modelSetup })
        {
            var right = button.TranslatePoint(new Point(button.Bounds.Width, 0), window)!.Value.X;
            Assert.True(right <= client.Width, $"「{button.Content}」被挤出窗口（右缘 {right:F0}，窗口 {client.Width:F0}）");
        }

        // Settings and diagnostics moved to the sidebar; both remain reachable at 860px.
        Assert.True(ByAutomationName<Button>(window, "打开设置")!.IsEffectivelyVisible);
        Assert.True(ByAutomationName<Button>(window, "打开本地诊断")!.IsEffectivelyVisible);
        Assert.True(ByAutomationName<Button>(window, "暂停或恢复采集")!.IsEffectivelyVisible);

        // The sidebar collapses at this width, but the data boundary is a privacy guarantee and
        // must stay visible rather than disappear with the labels.
        Assert.True(shell.IsSidebarCollapsed);
        var boundary = ByAutomationName<TextBlock>(window, "数据边界状态");
        Assert.True(boundary!.IsEffectivelyVisible);
        Assert.Contains("数据边界", boundary.Text ?? string.Empty, StringComparison.Ordinal);
        window.Close();
    });

    [Fact]
    public Task E2E_CollapsedSidebarCentersEveryRailIcon() => RunInHeadlessSession(async () =>
    {
        // 折叠后只剩 64px 图标轨道：标签隐藏，图标必须居中在轨道里，而不是留着展开时的左对齐。
        using var shell = CreateFullShell();
        var window = new MainWindow { DataContext = shell, Width = 1240, Height = 800 };
        window.Show();
        await shell.InitializeAsync();
        shell.IsSidebarCollapsed = true;
        Dispatcher.UIThread.RunJobs();

        var rail = Assert.IsType<Border>(Assert.IsType<Grid>(window.Content).Children[0]);
        Assert.Equal(shell.SidebarWidth, rail.Bounds.Width, 1);
        var railCenter = rail.TranslatePoint(new Point(rail.Bounds.Width / 2, 0), window)!.Value.X;

        double CenterX(Control control) =>
            control.TranslatePoint(new Point(control.Bounds.Width / 2, 0), window)!.Value.X;

        // 品牌方块 + 每个导航图标（macOS 无「菜单」按钮，Windows/Linux 多一个）。
        var icons = rail.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>()
            .Where(path => path.IsEffectivelyVisible)
            .Cast<Control>()
            .Append(rail.GetVisualDescendants().OfType<TextBlock>().Single(block => block.Text == "时"))
            .ToList();
        Assert.True(icons.Count >= 7, $"折叠侧栏只找到 {icons.Count} 个可见图标");
        foreach (var icon in icons)
        {
            var center = CenterX(icon);
            Assert.True(
                Math.Abs(center - railCenter) <= 1,
                $"折叠后 {Describe(icon)} 未居中（中心 {center:F1}，轨道中心 {railCenter:F1}）");
        }

        // 展开后恢复带标签的完整导航。
        shell.IsSidebarCollapsed = false;
        Dispatcher.UIThread.RunJobs();
        Assert.All(
            new[] { "时间线", "检索与问答", "日报与周报", "会议" },
            label => Assert.True(
                rail.GetVisualDescendants().OfType<TextBlock>()
                    .Single(block => block.Text == label)
                    .IsEffectivelyVisible,
                $"展开后「{label}」标签未恢复显示"));
        window.Close();
    });

    [Fact]
    public Task E2E_SidebarNavLeavesBreathingRoomAfterTheBrand() => RunInHeadlessSession(async () =>
    {
        // 品牌与四个导航项之间、导航项彼此之间都要留出可辨认的间距，不能层层贴在一起。
        using var shell = CreateFullShell();
        var window = new MainWindow { DataContext = shell, Width = 1240, Height = 800 };
        window.Show();
        await shell.InitializeAsync();
        Dispatcher.UIThread.RunJobs();

        var rail = Assert.IsType<Border>(Assert.IsType<Grid>(window.Content).Children[0]);
        var brand = rail.GetVisualDescendants().OfType<Grid>().Single(grid => grid.Classes.Contains("brandRow"));
        var items = rail.GetVisualDescendants().OfType<ListBoxItem>().ToList();
        Assert.Equal(4, items.Count);

        double Top(Control control) => control.TranslatePoint(new Point(0, 0), window)!.Value.Y;
        double Bottom(Control control) => control.TranslatePoint(new Point(0, control.Bounds.Height), window)!.Value.Y;

        Assert.True(
            Top(items[0]) - Bottom(brand) >= 8,
            $"品牌与第一个导航项只隔 {Top(items[0]) - Bottom(brand):F0}px");
        for (var index = 1; index < items.Count; index++)
        {
            var gap = Top(items[index]) - Bottom(items[index - 1]);
            Assert.True(gap >= 4, $"第 {index} 与第 {index + 1} 个导航项只隔 {gap:F0}px");
        }

        window.Close();
    });

    [Fact]
    public Task E2E_MinimumHeightKeepsEvidenceListUsableWhileAnswerIsShown() => RunInHeadlessSession(async () =>
    {
        var clock = new SystemClock();
        var timestamp = ((IClock)clock).Now();
        var evidence = new EvidenceReference(
            "E1", "cited", timestamp.LocalDate, timestamp.OccurredAtUtc, "TestApp", "Synthetic test event",
            "结构化证据摘录", false, "keyword+vector", 0.5);
        using var shell = CreateFullShell(
            evidenceSearch: new FakeEvidenceSearch(evidence),
            answerer: new LongAnswerer(evidence));
        var window = new MainWindow { DataContext = shell, Width = 860, Height = 660 };
        window.Show();
        await shell.InitializeAsync();
        shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Search;
        shell.Search!.Query = "迁移";
        await shell.Search.SearchCommand.ExecuteAsync(null);
        await shell.Search.AskCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => shell.Search.HasAnswer);
        Dispatcher.UIThread.RunJobs();

        var searchView = window.GetVisualDescendants().OfType<Views.Workspaces.SearchView>().Single();
        var evidenceItems = searchView.GetVisualDescendants().OfType<ItemsControl>()
            .Single(control => ReferenceEquals(control.ItemsSource, shell.Search.Evidence));
        var evidenceScroll = evidenceItems.GetVisualAncestors().OfType<ScrollViewer>().First();
        Assert.True(
            evidenceScroll.Bounds.Height >= 100,
            $"最小窗口下证据列表只剩 {evidenceScroll.Bounds.Height:F0}px，无法阅读");
        var header = searchView.GetVisualDescendants().OfType<TextBlock>()
            .First(block => block.Text == shell.Search.Evidence[0].Header);
        Assert.True(header.IsEffectivelyVisible);
        Assert.True(header.Bounds.Height > 0);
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

        for (var index = 0; index < WorkspaceViews.Length; index++)
        {
            var header = AllSectionHeaders[index];
            shell.SelectedWorkspaceIndex = index;
            await WaitUntilAsync(() => window.GetVisualDescendants().Any(
                visual => visual.GetType() == WorkspaceViews[index]));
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
        var settings = CreateSettingsWindow(shell, SettingsCategory.Capture);
        await WaitUntilAsync(() => settings.GetVisualDescendants().OfType<NumericUpDown>().Any(spinner => spinner.IsEffectivelyVisible));
        var spinners = settings.GetVisualDescendants().OfType<NumericUpDown>().Where(spinner => spinner.IsEffectivelyVisible).ToArray();
        Assert.Equal(2, spinners.Length);
        foreach (var spinner in spinners)
        {
            var name = AutomationProperties.GetName(spinner);
            var editor = spinner.GetVisualDescendants().OfType<TextBox>().Single();
            Assert.Equal(name, ControlAutomationPeer.CreatePeerForElement(editor)?.GetName());
            Assert.Contains(spinner.GetVisualDescendants().OfType<RepeatButton>(), button => ControlAutomationPeer.CreatePeerForElement(button)?.GetName() == "增加");
            Assert.Contains(spinner.GetVisualDescendants().OfType<RepeatButton>(), button => ControlAutomationPeer.CreatePeerForElement(button)?.GetName() == "减少");
        }
        settings.Close();

        shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Timeline;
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
        Assert.Equal(2, Grid.GetColumnSpan(help));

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
    public Task E2E_EveryAdvertisedShortcutIsBoundAndRouted() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateFullShell();
        var window = new MainWindow { DataContext = shell, Width = 1240, Height = 800 };
        window.Show();
        await shell.InitializeAsync();
        window.Activate();

        // The shortcut registry feeds the menu and the F1 sheet; every gesture it advertises must
        // exist on the window. Shift+F1 regressed exactly this way: it was listed but never bound.
        var boundGestures = window.KeyBindings
            .Select(binding => binding.Gesture)
            .OfType<KeyGesture>()
            .Select(gesture => (gesture.Key, gesture.KeyModifiers))
            .ToHashSet();
        foreach (var shortcut in ShellShortcutRegistry.Build(isMac: false))
        {
            Assert.Contains(
                (shortcut.Gesture.Key, shortcut.Gesture.KeyModifiers),
                boundGestures);
        }

        var diagnosticsRequested = 0;
        shell.DiagnosticsRequested += () => diagnosticsRequested++;
        window.KeyPress(Key.F1, RawInputModifiers.Shift, PhysicalKey.F1, "F1");
        await WaitUntilAsync(() => diagnosticsRequested == 1);

        window.KeyPress(Key.F1, RawInputModifiers.None, PhysicalKey.F1, "F1");
        await WaitUntilAsync(() => shell.IsShortcutHelpVisible);
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "Escape");
        await WaitUntilAsync(() => !shell.IsShortcutHelpVisible);

        window.Close();
    });

    [Fact]
    public Task E2E_WindowShortcutsDoNotReachThePagesBehindAModalLayer() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateFullShell();
        var window = new MainWindow { DataContext = shell, Width = 1240, Height = 800 };
        window.Show();
        await shell.InitializeAsync();
        window.Activate();
        shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Timeline;

        window.KeyPress(Key.F1, RawInputModifiers.None, PhysicalKey.F1, "F1");
        await WaitUntilAsync(() => shell.IsShortcutHelpVisible);
        Assert.True(shell.IsWindowModalOpen);
        Assert.False(shell.RefreshCurrentCommand.CanExecute(null));

        window.KeyPress(Key.D2, RawInputModifiers.Control, PhysicalKey.Digit2, "2");
        window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
        window.KeyPress(Key.F5, RawInputModifiers.None, PhysicalKey.F5, "F5");
        await Task.Delay(150);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal((int)WorkspaceKind.Timeline, shell.SelectedWorkspaceIndex);
        Assert.True(shell.IsShortcutHelpVisible);

        // F1 still closes the sheet, and the shortcuts work again straight away.
        window.KeyPress(Key.F1, RawInputModifiers.None, PhysicalKey.F1, "F1");
        await WaitUntilAsync(() => !shell.IsShortcutHelpVisible);
        Assert.False(shell.IsWindowModalOpen);
        Assert.True(shell.RefreshCurrentCommand.CanExecute(null));
        window.KeyPress(Key.D2, RawInputModifiers.Control, PhysicalKey.Digit2, "2");
        await WaitUntilAsync(() => shell.SelectedWorkspaceIndex == (int)WorkspaceKind.Search);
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

        Assert.Equal((int)WorkspaceKind.Timeline, shell.SelectedWorkspaceIndex);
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

        for (var index = 0; index < WorkspaceViews.Length; index++)
        {
            var header = AllSectionHeaders[index];
            shell.SelectedWorkspaceIndex = index;
            await WaitUntilAsync(() => window.GetVisualDescendants().Any(
                visual => visual.GetType() == WorkspaceViews[index]));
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
                // Status-bar items intentionally use the caption size; page/toolbar buttons stay on body.
                if (button.Classes.Contains("statusItem"))
                {
                    continue;
                }

                Assert.True(
                    Math.Abs(button.FontSize - DesignTokens.FontSize.Body) < 0.01,
                    $"「{header}」: 按钮「{button.Content}」字号 {button.FontSize} 与其他按钮不一致");
            }
        }

        // A forgotten size used to be invisible: the control fell back to the theme default.
        var diagnostics = CreateDiagnosticsWindow(shell);
        await WaitUntilAsync(() => diagnostics.GetVisualDescendants()
            .OfType<Views.Diagnostics.DiagnosticsView>().Any());
        var tabs = diagnostics.GetVisualDescendants().OfType<Views.Diagnostics.DiagnosticsView>().Single();
        var cardTitles = new Dictionary<string, TextBlock>(StringComparer.Ordinal);
        for (var index = 0; index < 5; index++)
        {
            tabs.SelectTab(index);
            Dispatcher.UIThread.RunJobs();
            foreach (var title in diagnostics.GetVisualDescendants().OfType<TextBlock>()
                         .Where(block => block.Classes.Contains("cardTitle")))
            {
                cardTitles[title.Text ?? string.Empty] = title;
            }
        }

        Assert.Equal(11, cardTitles.Count);
        Assert.All(cardTitles.Values, title =>
            Assert.True(Math.Abs(title.FontSize - DesignTokens.FontSize.Title) < 0.01, title.Text));
        diagnostics.Close();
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
        await WaitUntilAsync(() => shell.SelectedWorkspaceIndex == (int)WorkspaceKind.Search && HasTextBox(window, "检索关键词或问题"));
        var queryBox = TextBoxByName(window, "检索关键词或问题");
        Assert.Same(queryBox, window.FocusManager?.GetFocusedElement());

        window.KeyTextInput("迁移");
        await WaitUntilAsync(() => shell.Search!.Query == "迁移");

        // Enter runs the same command as 「检索证据」.
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
        await WaitUntilAsync(() => shell.Search!.Evidence.Count == 1);
        await WaitUntilAsync(() => HasButton(window, "定位"));
        Assert.True(ByAutomationName<AiAssistant.Desktop.Controls.EmptyState>(window, "证据空态") is { IsEffectivelyVisible: false });

        Click(window, "定位");
        await WaitUntilAsync(() => shell.Timeline.SelectedEvent?.Event.Id == "cited");
        Assert.Equal((int)WorkspaceKind.Timeline, shell.SelectedWorkspaceIndex);
        Assert.Contains("已定位", shell.Timeline.StatusMessage, StringComparison.Ordinal);
        window.Close();
    });

    [Fact]
    public Task E2E_SettingsWindowKeepsEditsWhenSwitchingCategories() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateFullShell();
        var main = new MainWindow { DataContext = shell, Width = 1240, Height = 800 };
        main.Show();
        await shell.InitializeAsync();

        var settings = CreateSettingsWindow(shell, SettingsCategory.Privacy);
        await WaitUntilAsync(() => settings.GetVisualDescendants().OfType<TextBox>()
            .Any(box => AutomationProperties.GetName(box) == "应用与窗口黑名单关键字"));
        var blacklist = settings.GetVisualDescendants().OfType<TextBox>()
            .Single(box => AutomationProperties.GetName(box) == "应用与窗口黑名单关键字");
        blacklist.Focus();
        settings.KeyTextInput("私人银行网银");
        settings.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, "\t");
        await WaitUntilAsync(() => shell.Capture.HasUnsavedChanges);

        // Switching categories is a view-model operation; the edits stay in the shared capture VM.
        var voiceIndex = shell.SettingsWindow!.Categories
            .Select((category, index) => (category, index))
            .Single(item => item.category.Key == SettingsCategory.Voice).index;
        shell.SettingsWindow.SelectedCategoryIndex = voiceIndex;
        await WaitUntilAsync(() => settings.GetVisualDescendants().OfType<Views.Settings.VoiceSettingsView>().Any());
        Assert.True(shell.Capture.HasUnsavedChanges);

        var privacyIndex = shell.SettingsWindow.Categories
            .Select((category, index) => (category, index))
            .Single(item => item.category.Key == SettingsCategory.Privacy).index;
        shell.SettingsWindow.SelectedCategoryIndex = privacyIndex;
        await WaitUntilAsync(() => settings.GetVisualDescendants().OfType<Views.Settings.PrivacySettingsView>().Any());
        Assert.Contains("私人银行网银", shell.Capture.BlacklistText, StringComparison.Ordinal);
        settings.Close();
        main.Close();
    });

    [Fact]
    public Task E2E_QuitUsesAConfirmationDialog() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateFullShell();
        var dialogs = new FakeDialogService(confirm: true);
        shell.DialogService = dialogs;
        var exited = false;
        shell.ExitRequested += (_, _) => exited = true;
        var window = new MainWindow { DataContext = shell, Width = 1240, Height = 800 };
        window.Show();
        await shell.InitializeAsync();

        await shell.RequestQuitCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => exited);

        Assert.Equal(1, dialogs.ConfirmCount);
        Assert.True(dialogs.LastRequest?.Destructive);
        Assert.False(dialogs.LastRequest?.DefaultConfirm);
        Assert.True(shell.IsExitRequested);
        window.Close();
    });

    [Fact]
    public Task E2E_FirstRunWizardCanBeSkippedAndReopened() => RunInHeadlessSession(async () =>
    {
        var clock = new SystemClock();
        var coordinator = new FakeCaptureCoordinator();
        var (onboarding, preferences, captureStarted) = CreateOnboarding(OnboardingState.NotStarted);
        using var shell = new ShellViewModel(
            new TimelineViewModel(new TimelineUseCase(new InMemoryEventRepository(), new FakeMediaStore(), clock)),
            new CaptureControlViewModel(new CaptureControlUseCase(coordinator, new FakeAutoStartService())),
            new DiagnosticsViewModel(new DiagnosticsUseCase(
                new ActionCapabilityProvider(), new FakeMaintenanceService(), coordinator, new TwentyJobsQueue())),
            new ReportsViewModel(
                new ReportUseCase(new FakeReportJobQueue(), new FakeReportRepository(), clock),
                TempArtifactDirectory.CreatePath("e2e-onboarding")),
            preferences: preferences,
            onboarding: onboarding,
            isCaptureStarted: () => captureStarted[0]);
        var window = new MainWindow { DataContext = shell, Width = 860, Height = 660 };
        window.Show();
        await shell.InitializeAsync();

        // The status bar must not claim capture before the privacy step starts it: the wizard
        // itself tells the user capture begins only after setup.
        Assert.False(captureStarted[0]);
        Assert.False(shell.IsCaptureRunning);
        Assert.Contains("采集尚未开始", shell.CaptureStatus, StringComparison.Ordinal);
        Assert.DoesNotContain("正在本机采集", shell.CaptureStatus, StringComparison.Ordinal);

        var wizard = Assert.IsType<Grid>(ByAutomationName<Control>(window, "首启设置向导"));
        await WaitUntilAsync(() => shell.IsOnboardingVisible && FocusIsInside(window, wizard));
        for (var i = 0; i < 8; i++)
        {
            window.KeyPress(Key.Tab, RawInputModifiers.Shift, PhysicalKey.Tab, "\t");
            Assert.True(FocusIsInside(window, wizard), $"第 {i + 1} 次 Shift+Tab 逃出了首启向导");
        }

        ClickControl(window, "跳过首启设置");
        await WaitUntilAsync(() => !shell.IsOnboardingVisible);
        Assert.True(captureStarted[0]);
        Assert.True(shell.IsCaptureRunning);
        Assert.Equal("正在本机采集", shell.CaptureStatus);
        Assert.True(shell.ShowOnboardingHint);
        Assert.True(ByAutomationName<Border>(window, "首启设置未完成")!.IsEffectivelyVisible);

        ClickControl(window, "继续首启设置");
        await WaitUntilAsync(() => shell.IsOnboardingVisible && FocusIsInside(window, wizard));
        Assert.False(ByAutomationName<Border>(window, "首启设置未完成")!.IsEffectivelyVisible);
        // Reopening the wizard in a running session must not withdraw the truthful capture claim.
        Assert.Equal("正在本机采集", shell.CaptureStatus);
        window.Close();
    });

    [Fact]
    public Task E2E_DeepLinksLandOnTheirWindowsAndCategories() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateFullShell(
            repository: new InMemoryEventRepository(),
            modelConfiguration: new UnconfiguredModelConfigurationAdmin(),
            jobQueue: new FailedReportJobQueue());
        var window = new MainWindow { DataContext = shell, Width = 1240, Height = 800 };
        window.Show();
        await shell.InitializeAsync();
        await WaitUntilAsync(() => shell.NeedsModelSetup && shell.HasFailedJobs);

        SettingsCategory? requestedSettings = null;
        var diagnosticsRequested = 0;
        shell.SettingsRequested += category => requestedSettings = category;
        shell.DiagnosticsRequested += () => diagnosticsRequested++;

        // The status bar announces both problems and leads to the surface that solves them.
        ClickControl(window, "未配置模型，前往设置");
        await WaitUntilAsync(() => requestedSettings == SettingsCategory.Model);
        Assert.Equal(SettingsCategory.Model, shell.SettingsWindow!.SelectedCategory?.Key);

        ClickControl(window, "有后台任务失败，前往诊断");
        await WaitUntilAsync(() => diagnosticsRequested == 1);

        // Diagnostics' own model link opens the same settings category.
        var diagnostics = CreateDiagnosticsWindow(shell);
        await WaitUntilAsync(() => diagnostics.GetVisualDescendants().OfType<Button>()
            .Any(button => AutomationProperties.GetName(button) == "前往设置配置模型"));
        ClickControl(diagnostics, "前往设置配置模型");
        await WaitUntilAsync(() => requestedSettings == SettingsCategory.Model);
        diagnostics.Close();

        // Every settings category is reachable programmatically (the rail drives the same setter).
        foreach (var category in shell.SettingsWindow.Categories.Select(item => item.Key))
        {
            shell.ShowSettings(category);
            Assert.Equal(category, shell.SettingsWindow.SelectedCategory?.Key);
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
            shell.ToggleThemeCommand.Execute(null);
            await WaitUntilAsync(() => app.RequestedThemeVariant == ThemeVariant.Dark);

            Assert.Equal("浅色模式", shell.ThemeToggleText);
            var dark = Assert.IsAssignableFrom<ISolidColorBrush>(ShellTheme.BuildThemeDictionary(isDark: true)["TextPrimaryBrush"]).Color;
            Assert.Equal(dark, Assert.IsAssignableFrom<ISolidColorBrush>(badge.Foreground).Color);
            Assert.NotEqual(before, dark);

            shell.ToggleThemeCommand.Execute(null);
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

        var settings = CreateSettingsWindow(shell, SettingsCategory.Mcp);
        await WaitUntilAsync(() => HasButton(settings, "显示令牌"));
        await ScrollIntoViewAndClick(settings, "显示令牌");
        await WaitUntilAsync(() => shell.Settings.HasError);

        // The reason sits on the page with the button that produced it; the diagnostics page is not
        // involved any more (it used to be the only place this message was displayed).
        var banner = ByAutomationName<Border>(settings, "设置操作失败")!;
        Assert.True(banner.IsEffectivelyVisible);
        var message = banner.GetVisualDescendants().OfType<TextBlock>().Single(block => block.Classes.Contains("liveError"));
        Assert.Contains("无法读取本地 MCP 令牌", message.Text, StringComparison.Ordinal);
        Assert.Equal(AutomationLiveSetting.Assertive, AutomationProperties.GetLiveSetting(message));
        Assert.False(shell.Diagnostics.HasError);
        settings.Close();
        window.Close();
    });

    [Fact]
    public Task E2E_UnsavedModelEditsStayInTheSettingsCategory() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateFullShell();
        var main = new MainWindow { DataContext = shell, Width = 1240, Height = 800 };
        main.Show();
        await shell.InitializeAsync();

        var settings = CreateSettingsWindow(shell, SettingsCategory.Model);
        await WaitUntilAsync(() => HasTextBox(settings, "对话模型名"));
        var modelName = TextBoxByName(settings, "对话模型名");
        modelName.Focus();
        settings.KeyTextInput("-edited");
        settings.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, "\t");
        await WaitUntilAsync(() => shell.Settings.HasUnsavedChanges);

        var captureIndex = shell.SettingsWindow!.Categories
            .Select((category, index) => (category, index))
            .Single(item => item.category.Key == SettingsCategory.Capture).index;
        shell.SettingsWindow.SelectedCategoryIndex = captureIndex;
        await WaitUntilAsync(() => settings.GetVisualDescendants().OfType<Views.Settings.CaptureSettingsView>().Any());
        Assert.True(shell.Settings.HasUnsavedChanges);

        var modelIndex = shell.SettingsWindow.Categories
            .Select((category, index) => (category, index))
            .Single(item => item.category.Key == SettingsCategory.Model).index;
        shell.SettingsWindow.SelectedCategoryIndex = modelIndex;
        await WaitUntilAsync(() => settings.GetVisualDescendants().OfType<Views.Settings.ModelSettingsView>().Any());
        Assert.Contains("-edited", shell.Settings.ModelConfig.ChatModel, StringComparison.Ordinal);
        settings.Close();
        main.Close();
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

        shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Reports;
        await WaitUntilAsync(() => HasButton(window, "区间"));
        Click(window, "区间");
        await WaitUntilAsync(() => reports.IsRangeView);
        reports.RangeFromDate = new DateTimeOffset(DateTime.Today.AddDays(-6));
        reports.RangeToDate = new DateTimeOffset(DateTime.Today);
        Click(window, "生成");
        await WaitUntilAsync(() => reports.IsRangeReportDegraded);

        SettingsCategory? requested = null;
        shell.SettingsRequested += category => requested = category;
        await ScrollIntoViewAndClickNamed(window, "配置模型以生成叙述总结");
        await WaitUntilAsync(() => requested == SettingsCategory.Model);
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
        shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Reports;
        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<Control>().Any(control => control.Classes.Contains("Heading1")));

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
        Assert.True(ByAutomationName<AiAssistant.Desktop.Controls.EmptyState>(window, "证据空态")!.IsEffectivelyVisible);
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
    /// Shell with every optional section present and populated: all settings categories render the
    /// same content a long-running install shows (events, a report version, a voice command,
    /// model + MCP settings).
    /// </summary>
    private static ShellViewModel CreateFullShell(
        IEventRepository? repository = null,
        IEvidenceSearch? evidenceSearch = null,
        IModelConfigurationAdmin? modelConfiguration = null,
        IReportJobQueue? jobQueue = null,
        ILocalMcpControl? mcp = null,
        ReportsViewModel? reports = null,
        IEvidenceQuestionAnswerer? answerer = null)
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
            ModelEndpointTier.LocalOffline, null));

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
                new EvidenceSearchUseCase(options.EvidenceSearch, answerer ?? new FakeAnswerer(), clock),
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

    private sealed class LongAnswerer(EvidenceReference evidence) : IEvidenceQuestionAnswerer
    {
        public Task<EvidenceQaAnswer> AnswerAsync(
            string question,
            DateOnly fromDate,
            DateOnly toDate,
            CancellationToken ct) =>
            Task.FromResult(new EvidenceQaAnswer(
                question,
                string.Join('\n', Enumerable.Repeat("这是一段较长的本地证据回答，用于验证最小窗口下证据列表仍有可用的可视高度。", 12)),
                [evidence],
                [evidence.EvidenceId],
                "fake",
                ModelEndpointTier.LocalOffline,
                false,
                null));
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
