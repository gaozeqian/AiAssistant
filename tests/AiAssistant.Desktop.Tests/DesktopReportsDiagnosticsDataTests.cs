using System.Runtime.CompilerServices;
using AiAssistant.Application.Policies;
using AiAssistant.Application.Ports;
using AiAssistant.Application.UseCases;
using AiAssistant.Core.Domain;
using AiAssistant.Core.Exceptions;
using AiAssistant.Core.ValueObjects;
using AiAssistant.Desktop.ViewModels;
using AiAssistant.Desktop.Views;
using AiAssistant.Desktop.Views.Settings;
using AiAssistant.Testing.Common;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AiAssistant.Desktop.Tests;

[Trait("Category", "UI")]
public sealed partial class DesktopViewModelTests
{
    [Fact]
    public Task Diagnostics_DisplaysRetentionLogs_AndGeneratesSanitizedPreview() => RunInHeadlessSession(async () =>
    {
        var coordinator = new FakeCaptureCoordinator();
        var retention = new FakeRetentionService();
        var logs = new FakeDiagnosticLogReader();
        var useCase = new DiagnosticsUseCase(
            new FakeCapabilityProvider(),
            new FakeMaintenanceService(),
            coordinator,
            new FakeReportJobQueue(),
            retention,
            logs);
        var viewModel = new DiagnosticsViewModel(useCase);

        await viewModel.RefreshCommand.ExecuteAsync(null);
        Assert.Contains("安全擦除过期或超限媒体 3 个", viewModel.RetentionText);
        Assert.Single(viewModel.RecentLogs);
        Assert.False(viewModel.HasExportPreview);
        Assert.StartsWith("最后刷新：", viewModel.HeaderSubtitle, StringComparison.Ordinal);
        Assert.DoesNotContain("Headless test platform", viewModel.HeaderSubtitle, StringComparison.Ordinal);
        Assert.Contains("平台：Headless test platform", viewModel.SummaryText, StringComparison.Ordinal);

        await viewModel.GeneratePreviewCommand.ExecuteAsync(null);
        Assert.True(viewModel.HasExportPreview);
        Assert.Contains("capturePipeline", viewModel.ExportPreviewJson);
    });

    [Fact]
    public async Task Diagnostics_ShowsFirstRunFunnel_WithTimeToFirstReport()
    {
        var started = new DateTimeOffset(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);
        var preferences = new FakeUserPreferencesAdmin();
        preferences.SetCurrent(new UserPreferencesSnapshot(
            "light", [], [], 90, 90, true, false, "sherpa", null, 47831,
            OnboardingStartedAtUtc: started,
            OnboardingCompletedAtUtc: started.AddMinutes(4)));
        var reports = new FakeReportRepository();
        await reports.AppendAsync(
            new DateOnly(2026, 12, 10),
            "# report",
            "{}",
            "fake",
            ModelEndpointTier.LocalOffline,
            false,
            ReportTriggerSource.Manual,
            started.AddMinutes(9),
            CancellationToken.None);
        var useCase = new DiagnosticsUseCase(
            new FakeCapabilityProvider(),
            new FakeMaintenanceService(),
            new FakeCaptureCoordinator(),
            new FakeReportJobQueue(),
            preferencesAdmin: preferences,
            reportRepository: reports);
        var viewModel = new DiagnosticsViewModel(useCase);

        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.True(viewModel.HasOnboardingFunnel);
        Assert.Contains("首份日报", viewModel.OnboardingFunnelText, StringComparison.Ordinal);
        Assert.Contains("9 分钟", viewModel.OnboardingFunnelText, StringComparison.Ordinal);
    }

    [Fact]
    public void CapabilityActions_MatchRemediationInsteadOfAlwaysOpeningSettings()
    {
        var permission = CapabilityActionResolver.Resolve(
            CapabilityState.PermissionRequired(CapabilityKind.ScreenCapture, "需要权限", "请授予屏幕录制。"));
        Assert.NotNull(permission);
        Assert.Equal("去授权", permission!.Label);
        Assert.Equal(CapabilityActionKind.OpenPermissionSettings, permission.Kind);
        // Linux has no cross-desktop deep link, so the button is intentionally hidden there.
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
        {
            Assert.NotNull(CapabilityActionResolver.SettingsUri(permission.PermissionTarget));
            Assert.True(CapabilityActionResolver.IsAvailable(permission));
        }
        else
        {
            Assert.Null(CapabilityActionResolver.SettingsUri(permission.PermissionTarget));
            Assert.False(CapabilityActionResolver.IsAvailable(permission));
        }

        var voice = CapabilityActionResolver.Resolve(
            CapabilityState.Degraded(CapabilityKind.WakeWord, "语音可选", "请安装模型。"));
        Assert.NotNull(voice);
        Assert.Equal("前往语音", voice!.Label);
        Assert.Equal(CapabilityActionKind.OpenVoicePage, voice.Kind);

        // No remediation hint means there is nothing actionable; an unconditional settings button was wrong.
        Assert.Null(CapabilityActionResolver.Resolve(
            CapabilityState.Degraded(CapabilityKind.Ocr, "按需兜底")));

        // OCR assets are installed outside the app, so the only useful follow-up is a fresh probe.
        var ocr = CapabilityActionResolver.Resolve(
            CapabilityState.Degraded(CapabilityKind.Ocr, "OCR 模型资产未安装", "安装后点击「重新检查」。"));
        Assert.Equal(CapabilityActionKind.RetryDiagnostics, ocr!.Kind);
        Assert.Equal("重新检查", ocr.Label);
        Assert.Equal(
            CapabilityActionKind.RetryDiagnostics,
            CapabilityActionResolver.Resolve(
                CapabilityState.PermissionRequired(CapabilityKind.Ocr, "OCR 模型资产未安装", "安装后点击「重新检查」。"))!.Kind);

        // A failed microphone is retried by re-arming voice, not by probing the same broken device.
        var audio = CapabilityActionResolver.Resolve(
            CapabilityState.Unavailable(CapabilityKind.AudioCapture, "采集不可用", "请在「语音」页重新启用。"));
        Assert.Equal(CapabilityActionKind.OpenVoicePage, audio!.Kind);

        var keyStore = CapabilityActionResolver.Resolve(
            CapabilityState.PermissionRequired(CapabilityKind.KeyStore, "已锁定", "解锁后重试。"));
        Assert.Equal(CapabilityActionKind.RetryDiagnostics, keyStore!.Kind);

        // Voice models can be ready while the session is off: the hint must survive as a real action.
        var disabledVoice = new CapabilityState(
            CapabilityKind.WakeWord,
            CapabilityStatus.Supported,
            "唤醒词与语音命令可用，语音未启用",
            "在「语音」页启用后才会监听唤醒词。");
        var voiceAction = CapabilityActionResolver.Resolve(disabledVoice);
        Assert.Equal(CapabilityActionKind.OpenVoicePage, voiceAction!.Kind);
        Assert.Equal("前往语音", voiceAction.Label);
        Assert.Equal("在「语音」页启用后才会监听唤醒词。", new CapabilityItem(disabledVoice).RemediationHint);
    }

    [Fact]
    public void CapabilityItems_NeverClaimNothingToDoWhileAttentionIsNeeded()
    {
        var supported = new CapabilityItem(CapabilityState.Supported(CapabilityKind.SystemTray, "已启用"));
        Assert.Equal("无需额外操作", supported.RemediationHint);
        Assert.False(supported.NeedsAttention);

        var degraded = new CapabilityItem(CapabilityState.Degraded(CapabilityKind.Ocr, "模型缺失"));
        Assert.Equal("暂无可执行操作", degraded.RemediationHint);
        Assert.True(degraded.NeedsAttention);
    }

    [Fact]
    public async Task Diagnostics_ExportsExactlyThePreviewTheUserConfirmed()
    {
        var logs = new RecordingDiagnosticLogReader();
        var useCase = new DiagnosticsUseCase(
            new FakeCapabilityProvider(),
            new FakeMaintenanceService(),
            new FakeCaptureCoordinator(),
            new FakeReportJobQueue(),
            logReader: logs);
        var viewModel = new DiagnosticsViewModel(
            useCase,
            exportDirectory: TempArtifactDirectory.CreatePath("diag-export"));

        Assert.False(viewModel.CanExportPreview);
        await viewModel.ExportPreviewCommand.ExecuteAsync(null);
        Assert.Null(logs.ConfirmedJson);

        await viewModel.GeneratePreviewCommand.ExecuteAsync(null);
        Assert.True(viewModel.CanExportPreview);
        var preview = viewModel.ExportPreviewJson;
        Assert.Contains("预览已生成", viewModel.ExportStatusText, StringComparison.Ordinal);

        await viewModel.ExportPreviewCommand.ExecuteAsync(null);
        Assert.Equal(preview, logs.ConfirmedJson);
    }

    [Fact]
    public async Task Diagnostics_RecentJobsDisplayIsCappedButExportKeepsTheFullTail()
    {
        var queue = new TwentyJobsQueue();
        var useCase = new DiagnosticsUseCase(
            new FakeCapabilityProvider(),
            new FakeMaintenanceService(),
            new FakeCaptureCoordinator(),
            queue);
        var viewModel = new DiagnosticsViewModel(useCase);

        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(DiagnosticsViewModel.RecentJobDisplayLimit, viewModel.RecentJobs.Count);
        Assert.Contains("共 20 条", viewModel.RecentJobsSummary, StringComparison.Ordinal);
        Assert.Equal(20, queue.LastRequestedLimit);
    }

    [Fact]
    public Task DiagnosticsLayout_ExportCardIsAdjacentAndActionLabelsAreNotClipped() => RunInHeadlessSession(async () =>
    {
        var clock = new SystemClock();
        var coordinator = new FakeCaptureCoordinator();
        var diagnostics = new DiagnosticsViewModel(
            new DiagnosticsUseCase(
                new ActionCapabilityProvider(),
                new FakeMaintenanceService(),
                coordinator,
                new TwentyJobsQueue()));
        var settings = new SettingsViewModel(mcp: new ConfiguredMcpControl(), modelConfiguration: new ConfiguredModelsAdmin());
        var shell = new ShellViewModel(
            new TimelineViewModel(new TimelineUseCase(new InMemoryEventRepository(), new FakeMediaStore(), clock)),
            new CaptureControlViewModel(new CaptureControlUseCase(coordinator, new FakeAutoStartService())),
            diagnostics,
            new ReportsViewModel(
                new ReportUseCase(new FakeReportJobQueue(), new FakeReportRepository(), clock),
                TempArtifactDirectory.CreatePath("diag-layout")),
            data: new DataManagementViewModel(new FakeDataDeletionService()),
            settings: settings);
        var window = CreateDiagnosticsWindow(shell);
        await shell.InitializeAsync();
        Dispatcher.UIThread.RunJobs();

        var tabs = window.GetVisualDescendants().OfType<Views.Diagnostics.DiagnosticsView>().Single();
        tabs.SelectTab(1);
        Dispatcher.UIThread.RunJobs();

        // 前往语音 is available on every OS; 去授权 is hidden on Linux where no deep link exists.
        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<Button>()
            .Any(button => button.IsVisible && button.Content?.ToString() == "前往语音"));
        var actionButtons = window.GetVisualDescendants().OfType<Button>()
            .Where(button => button.IsVisible && button.Content?.ToString() is "去授权" or "前往语音")
            .ToList();
        Assert.NotEmpty(actionButtons);
        foreach (var button in actionButtons)
        {
            var presenter = button.GetVisualDescendants().OfType<ContentPresenter>().FirstOrDefault();
            Assert.NotNull(presenter);
            Assert.True(
                button.Bounds.Width >= presenter!.DesiredSize.Width - 1,
                $"操作按钮文字被裁剪：{button.Content} / {button.Bounds.Width} vs {presenter.DesiredSize.Width}");
        }

        tabs.SelectTab(4);
        Dispatcher.UIThread.RunJobs();
        await diagnostics.GeneratePreviewCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<Button>()
            .Any(button => button.Content?.ToString() == "生成预览"));

        var generate = window.GetVisualDescendants().OfType<Button>()
            .First(button => button.Content?.ToString() == "生成预览");
        var cardTitle = window.GetVisualDescendants().OfType<TextBlock>()
            .First(block => block.Text?.StartsWith("诊断导出（脱敏）", StringComparison.Ordinal) == true);
        var gap = Math.Abs(
            cardTitle.TransformToVisual(window)!.Value.Transform(new Point(0, 0)).Y
            - generate.TransformToVisual(window)!.Value.Transform(new Point(0, 0)).Y);
        Assert.InRange(gap, 0, 300);

        Assert.Equal(DiagnosticsViewModel.RecentJobDisplayLimit, diagnostics.RecentJobs.Count);
        window.Close();
    });

    [Fact]
    public Task DiagnosticsHeader_RefreshButtonStaysClearOfVerticalScrollBar() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateShell();
        await shell.InitializeAsync();
        var window = CreateDiagnosticsWindow(shell);
        await WaitUntilAsync(() => HasButton(window, "重新检查"));

        var refresh = ButtonByText(window, "重新检查");
        // 顶部操作区固定在标签页之外，滚动内容不再从按钮下方穿过去。
        Assert.DoesNotContain(refresh.GetVisualAncestors(), ancestor => ancestor is ScrollViewer);

        var scrollViewer = window.GetVisualDescendants().OfType<ScrollViewer>()
            .First(view => view.GetVisualDescendants().OfType<TextBlock>()
                .Any(block => block.Text == "加密数据库"));
        var buttonBottom = refresh.TransformToVisual(window)!.Value.Transform(new Point(0, refresh.Bounds.Height)).Y;
        var scrollTop = scrollViewer.TransformToVisual(window)!.Value.Transform(new Point(0, 0)).Y;
        Assert.True(
            buttonBottom <= scrollTop - 1,
            $"「重新检查」按钮下缘 {buttonBottom:F1} 应位于滚动区上缘 {scrollTop:F1} 之上");
        window.Close();
    });

    [Fact]
    public Task ReportsPanel_LoadsVersionStandupAndExportsMarkdown() => RunInHeadlessSession(async () =>
    {
        var clock = new SystemClock();
        var repository = new FakeReportRepository();
        var date = DateOnly.FromDateTime(DateTime.Today);
        await repository.AppendAsync(
            date,
            "# 今日日报\n\n## 概览\n完成 S5 日报闭环。",
            """{"Standup":{"Yesterday":"完成模型网关","Today":"接入日报面板","Blockers":[]}}""",
            "gemma4:12b",
            ModelEndpointTier.LocalOffline,
            true,
            ReportTriggerSource.Manual,
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        var exportDirectory = TempArtifactDirectory.CreatePath("reports");
        var viewModel = new ReportsViewModel(new ReportUseCase(new FakeReportJobQueue(), repository, clock), exportDirectory);

        await viewModel.InitializeAsync();
        Assert.True(viewModel.HasReport);
        Assert.Single(viewModel.Versions);
        Assert.Contains("完成 S5 日报闭环", viewModel.Markdown, StringComparison.Ordinal);
        Assert.Contains("完成模型网关", viewModel.StandupText, StringComparison.Ordinal);

        await viewModel.ExportCommand.ExecuteAsync(null);
        var files = Directory.GetFiles(exportDirectory, "*.md");
        Assert.Single(files);
        Assert.Contains("S5", await File.ReadAllTextAsync(files[0]), StringComparison.Ordinal);
        Directory.Delete(exportDirectory, recursive: true);
    });

    [Fact]
    public Task ReportsPanel_ConfirmsDraftAndExportsTheReviewStamp() => RunInHeadlessSession(async () =>
    {
        var repository = new FakeReportRepository();
        var date = DateOnly.FromDateTime(DateTime.Today);
        await repository.AppendAsync(
            date,
            "# 今日日报\n\n## 概览\n完成日报审阅闭环。",
            """{"Standup":{"Yesterday":"","Today":"","Blockers":[]},"Evidence":[{"Number":1,"Title":"secret event"}],"Citations":[{"Claim":"secret","EvidenceNumbers":[1]}],"AppCounts":{"SecretApp":1}}""",
            "gemma4:12b",
            ModelEndpointTier.LocalOffline,
            true,
            ReportTriggerSource.Manual,
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        var exportDirectory = TempArtifactDirectory.CreatePath("reports-review");
        var viewModel = new ReportsViewModel(
            new ReportUseCase(new FakeReportJobQueue(), repository, new SystemClock()),
            exportDirectory);

        await viewModel.InitializeAsync();
        Assert.Equal("草稿", viewModel.ReviewStateText);
        Assert.True(viewModel.CanConfirm);

        viewModel.ReviewNote = "已核对来源";
        await viewModel.SaveReviewNoteCommand.ExecuteAsync(null);
        Assert.Contains("备注已保存", viewModel.ReviewStatusMessage, StringComparison.Ordinal);

        await viewModel.ConfirmReportCommand.ExecuteAsync(null);
        Assert.True(viewModel.IsConfirmed);
        Assert.Equal("已确认", viewModel.ReviewStateText);
        Assert.False(viewModel.CanConfirm);
        Assert.True(viewModel.CanReopen);

        await viewModel.ExportCommand.ExecuteAsync(null);
        var files = Directory.GetFiles(exportDirectory, "*.md");
        Assert.Single(files);
        var exported = await File.ReadAllTextAsync(files[0]);
        Assert.Contains("审阅状态", exported, StringComparison.Ordinal);
        Assert.Contains("已核对来源", exported, StringComparison.Ordinal);

        // Team/client exports must not carry the internal note or the evidence sidecar.
        viewModel.SelectedAudience = viewModel.AudienceOptions
            .First(option => option.Kind == ReportAudience.ClientProgress);
        await viewModel.ExportCommand.ExecuteAsync(null);
        var clientMarkdown = await File.ReadAllTextAsync(files[0]);
        Assert.DoesNotContain("已核对来源", clientMarkdown, StringComparison.Ordinal);
        Assert.DoesNotContain("审阅状态", clientMarkdown, StringComparison.Ordinal);
        var jsonFile = Assert.Single(Directory.GetFiles(exportDirectory, "*.json"));
        var clientJson = await File.ReadAllTextAsync(jsonFile);
        Assert.DoesNotContain("Evidence", clientJson, StringComparison.Ordinal);
        Assert.DoesNotContain("Citations", clientJson, StringComparison.Ordinal);
        Assert.DoesNotContain("SecretApp", clientJson, StringComparison.Ordinal);

        // Returning to draft keeps the human note instead of erasing it.
        await viewModel.ReopenReportCommand.ExecuteAsync(null);
        Assert.False(viewModel.IsConfirmed);
        Assert.Equal("已核对来源", viewModel.ReviewNote);
        Directory.Delete(exportDirectory, recursive: true);
    });


    [Fact]
    public Task ReportsPanel_ComparesVersionsAndReportsTheDiffSummary() => RunInHeadlessSession(async () =>
    {
        var repository = new FakeReportRepository();
        var date = DateOnly.FromDateTime(DateTime.Today);
        await repository.AppendAsync(
            date,
            "# 日报\n\n- 旧结论",
            """{"Standup":{"yesterday":"","today":"","blockers":[]}}""",
            "gemma4:12b",
            ModelEndpointTier.LocalOffline,
            false,
            ReportTriggerSource.Manual,
            DateTimeOffset.UtcNow.AddMinutes(-1),
            CancellationToken.None);
        await repository.AppendAsync(
            date,
            "# 日报\n\n- 新结论",
            """{"Standup":{"yesterday":"","today":"","blockers":[]}}""",
            "gemma4:12b",
            ModelEndpointTier.LocalOffline,
            false,
            ReportTriggerSource.Manual,
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        var viewModel = new ReportsViewModel(
            new ReportUseCase(new FakeReportJobQueue(), repository, new SystemClock()),
            TempArtifactDirectory.CreatePath("reports-diff"));

        await viewModel.InitializeAsync();
        Assert.True(viewModel.CanCompareVersions);

        viewModel.ToggleDiffCommand.Execute(null);

        Assert.True(viewModel.IsDiffVisible);
        Assert.Contains(viewModel.DiffLines, line => line.IsRemoved && line.DisplayText.EndsWith("旧结论", StringComparison.Ordinal));
        Assert.Contains(viewModel.DiffLines, line => line.IsAdded && line.DisplayText.EndsWith("新结论", StringComparison.Ordinal));
        Assert.Contains("−1 行", viewModel.DiffSummary, StringComparison.Ordinal);
        Assert.Contains("+1 行", viewModel.DiffSummary, StringComparison.Ordinal);

        viewModel.ToggleDiffCommand.Execute(null);
        Assert.False(viewModel.IsDiffVisible);
    });

    [Fact]
    public Task ReportsPanel_ShowsClaimEvidence_AndNavigatesToTheExactEvent() => RunInHeadlessSession(async () =>
    {
        var repository = new FakeReportRepository();
        var date = DateOnly.FromDateTime(DateTime.Today);
        await repository.AppendAsync(
            date,
            "# 今日日报\n\n## 关键成果\n- 完成迁移 [E1]\n- 未引用结论",
            """
            {"Standup":{"yesterday":"","today":"","blockers":[]},
             "Evidence":[{"Number":1,"EventId":"evt_1","LocalDate":"2026-11-20","LocalTime":"09:15","AppName":"Rider","Title":"Main.cs","Summary":"完成迁移"}],
             "Citations":[{"Section":"highlights","Index":0,"Claim":"完成迁移","EvidenceNumbers":[1]},
                          {"Section":"highlights","Index":1,"Claim":"未引用结论","EvidenceNumbers":[]}]}
            """,
            "gemma4:12b",
            ModelEndpointTier.LocalOffline,
            false,
            ReportTriggerSource.Manual,
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        var viewModel = new ReportsViewModel(
            new ReportUseCase(new FakeReportJobQueue(), repository, new SystemClock()),
            TempArtifactDirectory.CreatePath("reports-evidence"));

        await viewModel.InitializeAsync();

        Assert.True(viewModel.HasReportClaims);
        Assert.Equal(2, viewModel.ReportClaims.Count);
        Assert.Contains("1 条结论已回链", viewModel.ReportEvidenceSummary, StringComparison.Ordinal);
        Assert.Contains("1 条未引用", viewModel.ReportEvidenceSummary, StringComparison.Ordinal);
        Assert.False(viewModel.ReportClaims[0].IsUncited);
        Assert.True(viewModel.ReportClaims[1].IsUncited);

        EvidenceNavigationRequest? request = null;
        viewModel.EvidenceNavigationRequested += (_, value) => request = value;
        viewModel.ReportClaims[0].Evidence[0].OpenCommand.Execute(null);

        Assert.NotNull(request);
        Assert.Equal("evt_1", request!.EventId);
        Assert.Equal(new DateOnly(2026, 11, 20), request.LocalDate);
    });

    [Fact]
    public Task ReportsPanel_ReadsPersistedLowercaseStandupFields() => RunInHeadlessSession(async () =>
    {
        var clock = new SystemClock();
        var repository = new FakeReportRepository();
        var date = DateOnly.FromDateTime(DateTime.Today);
        // Production stats JSON is serialized from DailyReportStats, whose ReportStandup members
        // carry lowercase [JsonPropertyName] attributes because the same type is the model schema.
        await repository.AppendAsync(
            date,
            "# 今日日报",
            """
            {"LocalDate":"2026-11-27","EventCount":12,"SegmentCount":3,"ActiveMinutes":95,
             "AppCounts":{"Rider":12},
             "Standup":{"yesterday":"完成模型网关","today":"接入日报面板","blockers":["等待设计评审"]},
             "ModelId":"gemma4:12b","EndpointTier":"LocalOffline","RedactionApplied":false}
            """,
            "gemma4:12b",
            ModelEndpointTier.LocalOffline,
            false,
            ReportTriggerSource.Manual,
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        var viewModel = new ReportsViewModel(
            new ReportUseCase(new FakeReportJobQueue(), repository, clock),
            TempArtifactDirectory.CreatePath("reports-standup-lowercase"));

        await viewModel.InitializeAsync();

        Assert.Contains("完成模型网关", viewModel.StandupText, StringComparison.Ordinal);
        Assert.Contains("接入日报面板", viewModel.StandupText, StringComparison.Ordinal);
        Assert.Contains("等待设计评审", viewModel.StandupText, StringComparison.Ordinal);
    });

    [Fact]
    public Task ReportsPanel_ReportsEmptyStandupInsteadOfBlankLines() => RunInHeadlessSession(async () =>
    {
        var repository = new FakeReportRepository();
        await repository.AppendAsync(
            DateOnly.FromDateTime(DateTime.Today),
            "# 今日日报",
            """{"Standup":{"yesterday":"","today":"","blockers":[]}}""",
            "gemma4:12b",
            ModelEndpointTier.LocalOffline,
            false,
            ReportTriggerSource.Manual,
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        var viewModel = new ReportsViewModel(
            new ReportUseCase(new FakeReportJobQueue(), repository, new SystemClock()),
            TempArtifactDirectory.CreatePath("reports-standup-empty"));

        await viewModel.InitializeAsync();

        Assert.Equal("该版本没有站会内容", viewModel.StandupText);
    });

    [Fact]
    public Task ReportsPanel_LoadsAndSavesAutomaticSchedule() => RunInHeadlessSession(async () =>
    {
        var store = new RecordingScheduleSettingsStore(
            new ReportScheduleSettings(new TimeOnly(0, 30), Enabled: true));
        var viewModel = new ReportsViewModel(
            new ReportUseCase(new FakeReportJobQueue(), new FakeReportRepository(), new SystemClock()),
            TempArtifactDirectory.CreatePath("reports-schedule"),
            scheduleSettings: new ReportScheduleSettingsUseCase(store));

        await viewModel.InitializeAsync();
        Assert.True(viewModel.HasScheduleSettings);
        Assert.Equal(TimeSpan.FromMinutes(30), viewModel.ScheduleTime);
        Assert.True(viewModel.ScheduleEnabled);

        viewModel.ScheduleTime = new TimeSpan(2, 15, 0);
        viewModel.ScheduleEnabled = false;
        await viewModel.SaveScheduleCommand.ExecuteAsync(null);

        Assert.Equal(new TimeOnly(2, 15), store.Settings.DailyLocalTime);
        Assert.False(store.Settings.Enabled);
        // "已关闭"语义移到了折叠头摘要，块内状态只保留保存结果。
        Assert.Contains("已关闭", viewModel.ScheduleSummary, StringComparison.Ordinal);
        Assert.Equal("已保存", viewModel.ScheduleStatusMessage);
        Assert.False(viewModel.IsDailyScheduleExpanded);
    });

    [Fact]
    public Task Timeline_DeleteUndoFiltersAndExcludeApp() => RunInHeadlessSession(async () =>
    {
        var clock = new SystemClock();
        var timestamp = OccurredTimestamp.FromInstant(
            new DateTimeOffset(DateTime.Today.AddHours(12)),
            TimeZoneInfo.Local);
        var repository = new InMemoryEventRepository();
        repository.Events.Add(new ActivityEvent(
            "rider-window", timestamp, SourceKind.WindowActivity, "Rider", "迁移方案", extractedText: "迁移方案"));
        repository.Events.Add(new ActivityEvent(
            "rider-file", timestamp, SourceKind.FileActivity, "Rider", "迁移方案.cs", extractedText: "迁移方案"));
        repository.Events.Add(new ActivityEvent(
            "chrome", timestamp, SourceKind.WindowActivity, "Chrome", "周会", extractedText: "周会"));
        var preferences = new FakeUserPreferencesAdmin();
        var coordinator = new FakeCaptureCoordinator();
        var capture = new CaptureControlUseCase(coordinator, new FakeAutoStartService());
        using var viewModel = new TimelineViewModel(
            new TimelineUseCase(repository, new FakeMediaStore(), clock),
            preferences,
            capture);

        await viewModel.InitializeAsync();
        Assert.Equal(3, viewModel.Events.Count);
        Assert.Contains(viewModel.AppFilterOptions, option => option.Value == "Rider");

        viewModel.SelectedAppFilter = viewModel.AppFilterOptions.First(option => option.Value == "Rider");
        await WaitUntilAsync(() => viewModel.Events.Count == 2);
        viewModel.SelectedSourceFilter = viewModel.SourceFilterOptions.First(option => option.Value == SourceKind.WindowActivity);
        await WaitUntilAsync(() => viewModel.Events.Count == 1);

        // Two-click confirmation, then one-level undo.
        await viewModel.DeleteSelectedEventCommand.ExecuteAsync(null);
        Assert.True(viewModel.IsDeleteArmed);
        await viewModel.DeleteSelectedEventCommand.ExecuteAsync(null);
        Assert.Empty(viewModel.Events);
        Assert.True(viewModel.CanUndoDelete);
        await viewModel.UndoDeleteCommand.ExecuteAsync(null);
        Assert.Single(viewModel.Events);
        Assert.Equal("rider-window", viewModel.Events[0].Event.Id);

        // Excluding the app persists the same pattern the capture pipeline uses.
        await viewModel.ExcludeSelectedAppCommand.ExecuteAsync(null);
        Assert.True(viewModel.IsExcludeArmed);
        await viewModel.ExcludeSelectedAppCommand.ExecuteAsync(null);
        Assert.Contains("Rider", preferences.Current.CaptureBlacklist);
        Assert.True(coordinator.Policy.IsExcluded("Rider", null));

        var reportRequested = false;
        viewModel.ReportRefreshRequested += (_, _) => reportRequested = true;
        viewModel.OpenReportsCommand.Execute(null);
        Assert.True(reportRequested);
    });

    [Fact]
    public Task Timeline_MergesAdjacentSameAppEvents_AndUndoRestoresThem() => RunInHeadlessSession(async () =>
    {
        var clock = new SystemClock();
        var start = new DateTimeOffset(DateTime.Today.AddHours(12));
        OccurredTimestamp At(int minutes) => OccurredTimestamp.FromInstant(start.AddMinutes(minutes), TimeZoneInfo.Local);
        var repository = new InMemoryEventRepository();
        repository.Events.Add(new ActivityEvent(
            "rider-0", At(0), SourceKind.WindowActivity, "Rider", "迁移方案", extractedText: "方案 v1",
            endedAtUtc: start.AddMinutes(1)));
        repository.Events.Add(new ActivityEvent(
            "rider-1", At(2), SourceKind.WindowActivity, "Rider", "迁移方案", extractedText: "方案 v2",
            endedAtUtc: start.AddMinutes(3)));
        repository.Events.Add(new ActivityEvent(
            "rider-2", At(4), SourceKind.WindowActivity, "Rider", "迁移方案", extractedText: "方案 v3",
            endedAtUtc: start.AddMinutes(5)));
        repository.Events.Add(new ActivityEvent(
            "chrome", At(10), SourceKind.WindowActivity, "Chrome", "周会"));
        using var viewModel = new TimelineViewModel(
            new TimelineUseCase(repository, new FakeMediaStore(), clock));

        await viewModel.InitializeAsync();
        viewModel.SelectedEvent = viewModel.Events.First(item => item.Event.Id == "rider-1");

        await viewModel.MergeSelectedEventCommand.ExecuteAsync(null);
        Assert.True(viewModel.IsMergeArmed);
        Assert.Equal(4, viewModel.Events.Count);

        await viewModel.MergeSelectedEventCommand.ExecuteAsync(null);
        Assert.Equal(2, viewModel.Events.Count);
        Assert.True(viewModel.CanUndoMerge);
        Assert.False(viewModel.CanUndoDelete);
        var merged = viewModel.Events.First(item => item.IsMerged);
        Assert.Equal(merged.Event.Id, viewModel.SelectedEvent?.Event.Id);
        Assert.Equal(start.AddMinutes(0), merged.Event.Timestamp.OccurredAtUtc.ToLocalTime());
        Assert.Equal(start.AddMinutes(5), merged.Event.EndedAtUtc?.ToLocalTime());
        Assert.Equal("方案 v1\n方案 v2\n方案 v3", merged.Event.ExtractedText);
        Assert.Contains("3 条", merged.MergeInfoText, StringComparison.Ordinal);

        await viewModel.UndoMergeCommand.ExecuteAsync(null);
        Assert.Equal(4, viewModel.Events.Count);
        Assert.False(viewModel.CanUndoMerge);
        Assert.DoesNotContain(viewModel.Events, item => item.IsMerged);
        Assert.Contains(viewModel.Events, item => item.Event.Id == "rider-0");
        Assert.Contains(viewModel.Events, item => item.Event.Id == "rider-1");
        Assert.Contains(viewModel.Events, item => item.Event.Id == "rider-2");
    });

    [Fact]
    public async Task Onboarding_Skip_StartsCaptureAndKeepsIncompleteHint()
    {
        var (onboarding, preferences, captureStarted) = CreateOnboarding(OnboardingState.NotStarted);
        var closed = false;
        onboarding.CloseRequested += (_, _) => closed = true;

        Assert.True(onboarding.ShouldShow);
        Assert.Equal(0, onboarding.CurrentStepIndex);

        await onboarding.SkipCommand.ExecuteAsync(null);

        Assert.True(captureStarted[0]);
        Assert.True(closed);
        Assert.Equal(OnboardingState.Skipped, preferences.Current.OnboardingState);
        Assert.False(onboarding.ShouldShow);
    }

    [Fact]
    public async Task Onboarding_PrivacyRequiresAcknowledgementThenStartsCapture()
    {
        var (onboarding, preferences, captureStarted) = CreateOnboarding(OnboardingState.Model);
        Assert.Equal(2, onboarding.CurrentStepIndex);

        await onboarding.NextCommand.ExecuteAsync(null);
        Assert.Contains("确认", onboarding.StatusMessage, StringComparison.Ordinal);
        Assert.Equal(OnboardingState.Model, preferences.Current.OnboardingState);
        Assert.False(captureStarted[0]);

        onboarding.PrivacyAcknowledged = true;
        await onboarding.NextCommand.ExecuteAsync(null);

        Assert.True(captureStarted[0]);
        Assert.Equal(OnboardingState.Privacy, preferences.Current.OnboardingState);
        Assert.Equal(3, onboarding.CurrentStepIndex);
        Assert.True(onboarding.ShouldShow); // the completion step is still part of the wizard

        var closed = false;
        onboarding.CloseRequested += (_, args) => closed = !args.OpenReports;
        // The footer's Next command is the same path as "完成" on the last step.
        await onboarding.NextCommand.ExecuteAsync(null);
        Assert.True(closed);
        Assert.Equal(OnboardingState.Done, preferences.Current.OnboardingState);
    }

    [Theory]
    [InlineData(OnboardingState.Permissions, 1)]
    [InlineData(OnboardingState.Model, 2)]
    [InlineData(OnboardingState.Privacy, 3)]
    public void Onboarding_ResumesAtThePersistedStep(OnboardingState state, int expectedStep)
    {
        var (onboarding, _, _) = CreateOnboarding(state);

        Assert.Equal(expectedStep, onboarding.CurrentStepIndex);
    }

    [Fact]
    public void Onboarding_PermissionRowsMapCapabilityStatusAndAction()
    {
        var (onboarding, _, _) = CreateOnboarding(
            OnboardingState.NotStarted,
            new CapabilityState(
                CapabilityKind.ScreenCapture,
                CapabilityStatus.PermissionRequired,
                "需要屏幕录制权限。",
                "请在系统设置中授权。"),
            new CapabilityState(
                CapabilityKind.AccessibilityText,
                CapabilityStatus.Supported,
                "辅助功能可用。"));

        var screen = Assert.Single(
            onboarding.Permissions,
            item => item.Kind == CapabilityKind.ScreenCapture);
        Assert.Equal("需要授权", screen.StatusText);
        Assert.NotNull(screen.ActionCommand);

        var accessibility = Assert.Single(
            onboarding.Permissions,
            item => item.Kind == CapabilityKind.AccessibilityText);
        Assert.True(accessibility.IsReady);
        Assert.Null(accessibility.ActionCommand);
    }

    [Fact]
    public async Task ModelConfigEditor_OnboardingSaveDefersTheRestart()
    {
        var admin = new RecordingModelConfigurationAdmin();
        var editor = new ModelConfigurationEditorViewModel(admin);
        var restarted = false;
        editor.RestartRequested += () => restarted = true;

        await editor.SaveModelConfigurationForOnboardingCommand.ExecuteAsync(null);

        Assert.NotNull(admin.Saved);
        Assert.True(editor.HasPendingRestart);
        Assert.False(restarted);
    }

    private static (OnboardingViewModel Onboarding, FakeUserPreferencesAdmin Preferences, bool[] CaptureStarted)
        CreateOnboarding(OnboardingState state, params CapabilityState[] capabilities)
    {
        var preferences = new FakeUserPreferencesAdmin();
        preferences.SetOnboardingStateAsync(state, CancellationToken.None).GetAwaiter().GetResult();
        var coordinator = new FakeCaptureCoordinator();
        var capture = new CaptureControlViewModel(
            new CaptureControlUseCase(coordinator, new FakeAutoStartService()));
        var modelConfig = new ModelConfigurationEditorViewModel(new RecordingModelConfigurationAdmin());
        var captureStarted = new bool[1];
        var onboarding = new OnboardingViewModel(
            preferences,
            new OnboardingCapabilityProvider(capabilities),
            capture,
            modelConfig,
            _ =>
            {
                captureStarted[0] = true;
                return Task.CompletedTask;
            });
        return (onboarding, preferences, captureStarted);
    }

    [Fact]
    public Task Shell_FirstRun_ShowsOnboardingOverlayAndSkipLeavesHint() => RunInHeadlessSession(async () =>
    {
        var clock = new SystemClock();
        var (onboarding, preferences, _) = CreateOnboarding(OnboardingState.NotStarted);
        using var shell = new ShellViewModel(
            new TimelineViewModel(new TimelineUseCase(new InMemoryEventRepository(), new FakeMediaStore(), clock)),
            new CaptureControlViewModel(new CaptureControlUseCase(new FakeCaptureCoordinator(), new FakeAutoStartService())),
            new DiagnosticsViewModel(
                new DiagnosticsUseCase(
                    new ActionCapabilityProvider(),
                    new FakeMaintenanceService(),
                    new FakeCaptureCoordinator(),
                    new TwentyJobsQueue())),
            new ReportsViewModel(
                new ReportUseCase(new FakeReportJobQueue(), new FakeReportRepository(), clock),
                TempArtifactDirectory.CreatePath("onboarding-shell")),
            preferences: preferences,
            onboarding: onboarding);
        var window = new MainWindow { DataContext = shell };
        window.Show();
        await shell.InitializeAsync();

        Assert.True(shell.IsOnboardingVisible);
        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<TextBlock>()
            .Any(block => block.Text == "开始使用时光"));
        var overlay = window.GetVisualDescendants().OfType<Grid>()
            .Single(grid => AutomationProperties.GetName(grid) == "首启设置向导");
        Assert.Equal(2, Grid.GetColumnSpan(overlay));

        await onboarding.SkipCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Assert.False(shell.IsOnboardingVisible);
        Assert.True(shell.ShowOnboardingHint);
        window.Close();
    });

    [Fact]
    public Task Shell_ReopeningOnboardingRequestsMainWindowActivation() => RunInHeadlessSession(async () =>
    {
        var clock = new SystemClock();
        var (onboarding, preferences, _) = CreateOnboarding(OnboardingState.Done);
        using var shell = new ShellViewModel(
            new TimelineViewModel(new TimelineUseCase(new InMemoryEventRepository(), new FakeMediaStore(), clock)),
            new CaptureControlViewModel(new CaptureControlUseCase(new FakeCaptureCoordinator(), new FakeAutoStartService())),
            new DiagnosticsViewModel(
                new DiagnosticsUseCase(
                    new ActionCapabilityProvider(),
                    new FakeMaintenanceService(),
                    new FakeCaptureCoordinator(),
                    new TwentyJobsQueue())),
            new ReportsViewModel(
                new ReportUseCase(new FakeReportJobQueue(), new FakeReportRepository(), clock),
                TempArtifactDirectory.CreatePath("onboarding-activation")),
            preferences: preferences,
            onboarding: onboarding);
        var activations = 0;
        shell.MainWindowActivationRequested += () => activations++;

        // The wizard starts from the general settings page when first-run setup is already done.
        Assert.False(shell.IsOnboardingVisible);
        shell.GeneralSettings.ReopenOnboardingCommand.Execute(null);
        await WaitUntilAsync(() => shell.IsOnboardingVisible);

        Assert.True(shell.IsOnboardingVisible);
        Assert.Equal(1, activations);
    });

    [Fact]
    public Task Shell_DataBoundaryStatus_TracksConsentAndPause() => RunInHeadlessSession(async () =>
    {
        var clock = new SystemClock();
        var coordinator = new FakeCaptureCoordinator();
        var consent = new FakePublicCloudConsentAdmin();
        var diagnostics = new DiagnosticsViewModel(
            new DiagnosticsUseCase(
                new ActionCapabilityProvider(),
                new FakeMaintenanceService(),
                coordinator,
                new TwentyJobsQueue()));
        var settings = new SettingsViewModel(
            modelConfiguration: new PublicCloudModelsAdmin(),
            publicCloudConsent: consent);
        using var shell = new ShellViewModel(
            new TimelineViewModel(new TimelineUseCase(new InMemoryEventRepository(), new FakeMediaStore(), clock)),
            new CaptureControlViewModel(new CaptureControlUseCase(coordinator, new FakeAutoStartService())),
            diagnostics,
            new ReportsViewModel(
                new ReportUseCase(new FakeReportJobQueue(), new FakeReportRepository(), clock),
                TempArtifactDirectory.CreatePath("data-boundary")),
            settings: settings);

        // The saved configuration already targets a public endpoint, but this session has not
        // granted consent: the header must say so instead of implying local-only traffic.
        Assert.Equal("数据边界：公网未授权", shell.DataBoundaryStatus);

        var model = shell.Settings.ModelConfig;
        Assert.Contains("正在采集", shell.TrayStatusText, StringComparison.Ordinal);
        Assert.Contains("公网未授权", shell.TrayStatusText, StringComparison.Ordinal);

        model.PublicCloudConsentAcknowledged = true;
        model.GrantPublicCloudConsentCommand.Execute(null);
        Assert.Equal("数据边界：公网已授权", shell.DataBoundaryStatus);
        Assert.True(model.HasConsentHistory);

        model.RevokePublicCloudConsentCommand.Execute(null);
        Assert.Equal("数据边界：公网未授权", shell.DataBoundaryStatus);

        await coordinator.PauseAsync("test", CancellationToken.None);
        Assert.Equal("数据边界：已暂停", shell.DataBoundaryStatus);
        Assert.Contains("已暂停采集", shell.TrayStatusText, StringComparison.Ordinal);
    });

    [Fact]
    public Task ReportsPanel_RealProgressDrivesStatusAndNotifiesScheduledCompletionOnce() => RunInHeadlessSession(async () =>
    {
        var clock = new SystemClock();
        var repository = new FakeReportRepository();
        var date = DateOnly.FromDateTime(DateTime.Today);
        var progress = new FakeReportProgressSource();
        var notifications = new FakeNotificationService();
        using var viewModel = new ReportsViewModel(
            new ReportUseCase(new FakeReportJobQueue(), repository, clock),
            TempArtifactDirectory.CreatePath("report-progress"),
            clock,
            progressSource: progress,
            notifications: notifications);
        await viewModel.InitializeAsync();

        var jobsChanged = 0;
        viewModel.ReportJobsChanged += (_, _) => jobsChanged++;

        progress.Raise(new ReportProgress(
            "job-1",
            date,
            ReportJobKind.Daily,
            ReportTriggerSource.ScheduledDaily,
            ReportJobStatus.Running,
            ReportProgressStage.Summarizing,
            "正在生成日报摘要",
            65));

        Assert.True(viewModel.IsGenerating);
        Assert.Equal(65, viewModel.ProgressPulse);
        Assert.Equal("正在生成日报摘要", viewModel.StatusMessage);

        await repository.AppendAsync(
            date,
            "# 已完成",
            "{}",
            "fake",
            ModelEndpointTier.LocalOffline,
            true,
            ReportTriggerSource.ScheduledDaily,
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        progress.Raise(new ReportProgress(
            "job-1",
            date,
            ReportJobKind.Daily,
            ReportTriggerSource.ScheduledDaily,
            ReportJobStatus.Completed,
            ReportProgressStage.Completed,
            "日报已生成",
            100));

        Assert.False(viewModel.IsGenerating);
        Assert.Equal(100, viewModel.ProgressPulse);
        await WaitUntilAsync(() => viewModel.Versions.Count == 1);
        var notified = Assert.Single(notifications.Sent);
        Assert.Contains("日报已生成", notified.Title + notified.Message, StringComparison.Ordinal);
        Assert.Equal("--show-reports", notified.ActivationArguments);
        Assert.Equal(1, jobsChanged);

        // Replaying the same completion must not notify or refresh again.
        progress.Raise(new ReportProgress(
            "job-1",
            date,
            ReportJobKind.Daily,
            ReportTriggerSource.ScheduledDaily,
            ReportJobStatus.Completed,
            ReportProgressStage.Completed,
            "日报已生成",
            100));
        Assert.Single(notifications.Sent);

        // A manual run is already visible in the page; it must not create a system notification.
        progress.Raise(new ReportProgress(
            "job-manual",
            date,
            ReportJobKind.Daily,
            ReportTriggerSource.Manual,
            ReportJobStatus.Completed,
            ReportProgressStage.Completed,
            "日报已生成",
            100));
        Assert.Single(notifications.Sent);
    });

    [Fact]
    public Task ReportsPanel_ExposesScheduleTimePickerAndToggle() => RunInHeadlessSession(async () =>
    {
        var store = new RecordingScheduleSettingsStore(
            new ReportScheduleSettings(new TimeOnly(0, 30), Enabled: true));
        using var voice = new VoiceControlViewModel(new FakeVoiceSession());
        using var shell = CreateShellWithVoice(
            voice,
            new ReportScheduleSettingsUseCase(store));
        var window = CreateSettingsWindow(shell, SettingsCategory.Reports);
        await shell.InitializeAsync();

        // 自动日报现在是可折叠块：先按 x:Name 找到它再展开，模板才会实例化内部控件。
        // （页面上还新增了「报告模板」Expander，不能再用“第一个可见 Expander”。）
        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<Expander>()
            .Any(item => item.Name == "DailyScheduleExpander"));
        window.GetVisualDescendants().OfType<Expander>()
            .First(item => item.Name == "DailyScheduleExpander").IsExpanded = true;
        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<TimePicker>().Any());
        // 自动日报与自动周报各有一个 TimePicker：按无障碍名称取日报那个。
        var picker = window.GetVisualDescendants().OfType<TimePicker>()
            .Single(item => AutomationProperties.GetName(item) == "自动日报检查时间");
        Assert.Equal(TimeSpan.FromMinutes(30), picker.SelectedTime);

        var toggle = window.GetVisualDescendants().OfType<ToggleSwitch>()
            .SingleOrDefault(item => AutomationProperties.GetName(item) == "启用自动日报");
        Assert.NotNull(toggle);
        Assert.True(toggle!.IsChecked);
        window.Close();
    });

    [Fact]
    public Task FullWindow_DataPageExposesBackupAndRetentionControls() => RunInHeadlessSession(async () =>
    {
        var data = new DataManagementViewModel(
            new FakeDataDeletionService(),
            maintenance: new RecordingMaintenanceService(),
            retention: new RecordingRetentionService(),
            retentionSettings: new RetentionSettingsUseCase(
                new RecordingRetentionSettingsStore(RetentionSettings.Default)));
        using var voice = new VoiceControlViewModel(new FakeVoiceSession());
        using var shell = CreateShellWithVoice(voice, data: data);
        await shell.InitializeAsync();
        var window = CreateSettingsWindow(shell, SettingsCategory.Data);

        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<Button>()
            .Any(button => AutomationProperties.GetName(button) == "导出加密备份"));

        Assert.NotNull(window.GetVisualDescendants().OfType<Button>()
            .SingleOrDefault(button => AutomationProperties.GetName(button) == "从备份恢复"));
        Assert.NotNull(window.GetVisualDescendants().OfType<Button>()
            .SingleOrDefault(button => AutomationProperties.GetName(button) == "保存保留设置"));

        var numbers = window.GetVisualDescendants().OfType<NumericUpDown>().ToArray();
        Assert.Equal(3, numbers.Length);
        Assert.Equal(30m, numbers[0].Value);
        Assert.Equal(7m, numbers[1].Value);
        Assert.Equal(0m, numbers[2].Value);

        // The numeric fields must round-trip into the view model, not just render.
        numbers[0].Value = 14;
        await WaitUntilAsync(() => data.MediaRetentionDays == 14);
        window.Close();
    });

    [Fact]
    public Task FullWindow_RetentionSpinnersUseCompactVerticalArrows() => RunInHeadlessSession(async () =>
    {
        var data = new DataManagementViewModel(
            new FakeDataDeletionService(),
            retention: new RecordingRetentionService(),
            retentionSettings: new RetentionSettingsUseCase(
                new RecordingRetentionSettingsStore(RetentionSettings.Default)));
        using var voice = new VoiceControlViewModel(new FakeVoiceSession());
        using var shell = CreateShellWithVoice(voice, data: data);
        await shell.InitializeAsync();
        var window = CreateSettingsWindow(shell, SettingsCategory.Data);

        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<NumericUpDown>().Count() == 3);
        foreach (var number in window.GetVisualDescendants().OfType<NumericUpDown>())
        {
            var spinner = number.GetVisualDescendants().OfType<ButtonSpinner>().Single();
            var panel = spinner.GetVisualDescendants().OfType<StackPanel>()
                .Single(item => item.Name == "PART_SpinnerPanel");
            Assert.Equal(Orientation.Vertical, panel.Orientation);

            var buttons = panel.GetVisualDescendants().OfType<RepeatButton>().ToArray();
            Assert.Equal(2, buttons.Length);
            Assert.All(buttons, button =>
            {
                Assert.Equal(18, button.Width);
                Assert.Equal(14, button.Height);
            });
        }

        window.Close();
    });

    [Fact]
    public Task FullWindow_DataProgressStaysInsideItsOwnCard() => RunInHeadlessSession(async () =>
    {
        var maintenance = new RecordingMaintenanceService();
        var gate = new TaskCompletionSource<bool>();
        maintenance.BackupGate = gate;
        var backupPath = Path.Combine(
            TempArtifactDirectory.CreatePath("backup-progress"),
            "aiassistant-backup-progress.zip");
        var data = new DataManagementViewModel(
            new FakeDataDeletionService(),
            maintenance: maintenance,
            retention: new RecordingRetentionService(),
            retentionSettings: new RetentionSettingsUseCase(
                new RecordingRetentionSettingsStore(RetentionSettings.Default)))
        {
            SaveFilePicker = new FakeSaveFilePicker(backupPath)
        };
        using var voice = new VoiceControlViewModel(new FakeVoiceSession());
        using var shell = CreateShellWithVoice(voice, data: data);
        await shell.InitializeAsync();
        var window = CreateSettingsWindow(shell, SettingsCategory.Data);

        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<Button>()
            .Any(button => AutomationProperties.GetName(button) == "导出加密备份"));
        await data.BackupCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => data.IsAwaitingBackupKey);
        data.BackupKeyConfirmed = true;
        var backup = data.ConfirmBackupCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => data.IsBackingUp);

        // The delete card used to host the only progress bar, so backup work showed up there.
        var bars = window.GetVisualDescendants().OfType<ProgressBar>().ToArray();
        var backupBar = bars.Single(bar => AutomationProperties.GetName(bar) == "备份恢复进度");
        var deleteBar = bars.Single(bar => AutomationProperties.GetName(bar) == "删除进度");
        var retentionBar = bars.Single(bar => AutomationProperties.GetName(bar) == "保留清理进度");
        Assert.True(backupBar.IsVisible);
        Assert.False(deleteBar.IsVisible);
        Assert.False(retentionBar.IsVisible);
        Assert.Equal("数据备份与恢复", OwningCardTitle(backupBar));
        Assert.Equal("删除本地数据", OwningCardTitle(deleteBar));
        Assert.Equal("保留与清理", OwningCardTitle(retentionBar));

        gate.SetResult(true);
        await backup;

        Assert.Contains("已导出加密备份", data.BackupStatusMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("已导出加密备份", data.DeleteStatusMessage, StringComparison.Ordinal);
        window.Close();
    });

    [Fact]
    public Task FullWindow_BusySectionDisablesEveryCardThatStartsWork() => RunInHeadlessSession(async () =>
    {
        var maintenance = new RecordingMaintenanceService { BackupGate = new TaskCompletionSource<bool>() };
        var data = new DataManagementViewModel(
            new FakeDataDeletionService(),
            maintenance: maintenance,
            retention: new RecordingRetentionService(),
            retentionSettings: new RetentionSettingsUseCase(
                new RecordingRetentionSettingsStore(RetentionSettings.Default)))
        {
            SaveFilePicker = new FakeSaveFilePicker(Path.Combine(
                TempArtifactDirectory.CreatePath("busy-buttons"),
                "aiassistant-busy.zip"))
        };
        using var voice = new VoiceControlViewModel(new FakeVoiceSession());
        using var shell = CreateShellWithVoice(voice, data: data);
        await shell.InitializeAsync();
        var window = CreateSettingsWindow(shell, SettingsCategory.Data);

        await WaitUntilAsync(() => HasButton(window, "导出加密备份…"));
        await data.BackupCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => data.IsAwaitingBackupKey);
        data.BackupKeyConfirmed = true;
        var backup = data.ConfirmBackupCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => data.IsBackingUp);

        // Only one section may run at a time. The delete card used to stay clickable during a
        // backup and could start a purge next to it; every work-starting button must be disabled.
        Assert.False(ButtonByText(window, "删除该日数据").IsEnabled);
        Assert.False(ButtonByText(window, "清空全部本地数据").IsEnabled);
        Assert.False(ButtonByText(window, "保存保留设置").IsEnabled);
        Assert.False(ButtonByText(window, "立即清理").IsEnabled);

        // The command refuses as well, so automation cannot bypass the disabled buttons.
        await data.DeleteDateCommand.ExecuteAsync(null);
        Assert.False(data.HasPending);

        maintenance.BackupGate!.SetResult(true);
        await backup;
        await WaitUntilAsync(() => !data.IsBusy);
        Assert.True(ButtonByText(window, "删除该日数据").IsEnabled);
        window.Close();
    });

    [Fact]
    public Task FullWindow_EveryProgressBarUsesTheSameDeterminatePulse() => RunInHeadlessSession(async () =>
    {
        var data = new DataManagementViewModel(
            new FakeDataDeletionService(),
            maintenance: new RecordingMaintenanceService(),
            retention: new RecordingRetentionService(),
            retentionSettings: new RetentionSettingsUseCase(
                new RecordingRetentionSettingsStore(RetentionSettings.Default)));
        using var voice = new VoiceControlViewModel(new FakeVoiceSession());
        using var shell = CreateShellWithVoice(voice, data: data);
        var window = new MainWindow { DataContext = shell };
        window.Show();
        await shell.InitializeAsync();

        // Indeterminate bars freeze once their view is detached and re-attached, and they look
        // different from the determinate pulse used by 日报/检索; every panel must match.
        var workspaces = new List<(int Index, Type View)>
        {
            ((int)WorkspaceKind.Timeline, typeof(Views.Workspaces.TimelineView)),
            ((int)WorkspaceKind.Reports, typeof(Views.Workspaces.ReportsView)),
        };
        if (shell.Search is not null)
        {
            workspaces.Add(((int)WorkspaceKind.Search, typeof(Views.Workspaces.SearchView)));
        }
        if (shell.Meetings is not null)
        {
            workspaces.Add(((int)WorkspaceKind.Meetings, typeof(Views.Workspaces.MeetingsView)));
        }

        var names = new List<string>();
        foreach (var (index, expected) in workspaces)
        {
            shell.SelectedWorkspaceIndex = index;
            await WaitUntilAsync(() => window.GetVisualDescendants().Any(visual => visual.GetType() == expected));
            CollectProgressBarNames(window, names);
        }

        var settings = CreateSettingsWindow(shell, SettingsCategory.Model);
        var settingsViews = new (SettingsCategory Key, Type View)[]
        {
            (SettingsCategory.General, typeof(Views.Settings.GeneralSettingsView)),
            (SettingsCategory.Capture, typeof(Views.Settings.CaptureSettingsView)),
            (SettingsCategory.Privacy, typeof(Views.Settings.PrivacySettingsView)),
            (SettingsCategory.Voice, typeof(Views.Settings.VoiceSettingsView)),
            (SettingsCategory.Reports, typeof(Views.Settings.ReportSettingsView)),
            (SettingsCategory.Model, typeof(Views.Settings.ModelSettingsView)),
            (SettingsCategory.Projects, typeof(Views.Settings.ProjectSettingsView)),
            (SettingsCategory.Calendar, typeof(Views.Settings.CalendarSettingsView)),
            (SettingsCategory.Mcp, typeof(Views.Settings.McpSettingsView)),
            (SettingsCategory.Data, typeof(Views.Settings.DataSettingsView)),
        };
        foreach (var (key, expected) in settingsViews)
        {
            shell.SettingsWindow.SelectCategory(key);
            await WaitUntilAsync(() => settings.GetVisualDescendants().Any(visual => visual.GetType() == expected));
            CollectProgressBarNames(settings, names);
        }

        var diagnostics = CreateDiagnosticsWindow(shell);
        await WaitUntilAsync(() => diagnostics.GetVisualDescendants().Any(
            visual => visual.GetType() == typeof(Views.Diagnostics.DiagnosticsView)));
        var tabs = diagnostics.GetVisualDescendants().OfType<Views.Diagnostics.DiagnosticsView>().Single();
        for (var index = 0; index < 5; index++)
        {
            tabs.SelectTab(index);
            Dispatcher.UIThread.RunJobs();
            CollectProgressBarNames(diagnostics, names);
        }

        // The data page keeps one bar per card; all three are on the shared pulse now.
        Assert.Contains("删除进度", names);
        Assert.Contains("备份恢复进度", names);
        Assert.Contains("保留清理进度", names);
        settings.Close();
        diagnostics.Close();
        window.Close();
    });

    private static void CollectProgressBarNames(Window window, List<string> names)
    {
        foreach (var bar in window.GetVisualDescendants().OfType<ProgressBar>())
        {
            Assert.False(bar.IsIndeterminate);
            Assert.Equal(0, bar.Minimum);
            Assert.Equal(100, bar.Maximum);
            names.Add(AutomationProperties.GetName(bar) ?? string.Empty);
        }
    }

    [Fact]
    public Task FullWindow_BackupKeyPanelRequiresSavedKeyConfirmation() => RunInHeadlessSession(async () =>
    {
        var data = new DataManagementViewModel(
            new FakeDataDeletionService(),
            maintenance: new RecordingMaintenanceService())
        {
            SaveFilePicker = new FakeSaveFilePicker(Path.Combine(
                TempArtifactDirectory.CreatePath("backup-key-panel"),
                "aiassistant-backup.zip"))
        };
        using var voice = new VoiceControlViewModel(new FakeVoiceSession());
        using var shell = CreateShellWithVoice(voice, data: data);
        await shell.InitializeAsync();
        var window = CreateSettingsWindow(shell, SettingsCategory.Data);

        await WaitUntilAsync(() => HasButton(window, "导出加密备份…"));
        await ScrollIntoViewAndClick(window, "导出加密备份…");
        await WaitUntilAsync(() => data.IsAwaitingBackupKey);
        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<Button>()
            .Any(button => string.Equals(button.Content?.ToString(), "开始导出", StringComparison.Ordinal)));

        var start = window.GetVisualDescendants().OfType<Button>()
            .Single(button => string.Equals(button.Content?.ToString(), "开始导出", StringComparison.Ordinal));
        var keyBox = window.GetVisualDescendants().OfType<TextBox>()
            .Single(box => AutomationProperties.GetName(box) == "备份密钥");
        Assert.Equal(data.PendingBackupKey, keyBox.Text);
        Assert.False(start.IsEnabled);

        var confirm = window.GetVisualDescendants().OfType<CheckBox>()
            .Single(box => AutomationProperties.GetName(box) == "确认已保存备份密钥");
        confirm.IsChecked = true;
        await WaitUntilAsync(() => data.BackupKeyConfirmed);
        Assert.True(start.IsEnabled);
        window.Close();
    });

    [Fact]
    public Task FullWindow_RestoreKeyPanelEnablesValidationAfterInput() => RunInHeadlessSession(async () =>
    {
        var data = new DataManagementViewModel(
            new FakeDataDeletionService(),
            maintenance: new RecordingMaintenanceService())
        {
            OpenFilePicker = new FakeOpenFilePicker(Path.Combine(
                TempArtifactDirectory.CreatePath("restore-key-panel"),
                "aiassistant-backup.zip"))
        };
        using var voice = new VoiceControlViewModel(new FakeVoiceSession());
        using var shell = CreateShellWithVoice(voice, data: data);
        await shell.InitializeAsync();
        var window = CreateSettingsWindow(shell, SettingsCategory.Data);

        await WaitUntilAsync(() => HasButton(window, "从备份恢复…"));
        await ScrollIntoViewAndClick(window, "从备份恢复…");
        await WaitUntilAsync(() => data.IsAwaitingRestoreKey);
        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<Button>()
            .Any(button => AutomationProperties.GetName(button) == "解密并校验备份"));

        var validate = window.GetVisualDescendants().OfType<Button>()
            .Single(button => AutomationProperties.GetName(button) == "解密并校验备份");
        Assert.False(validate.IsEnabled);

        var input = window.GetVisualDescendants().OfType<TextBox>()
            .Single(box => AutomationProperties.GetName(box) == "备份密钥输入");
        input.Text = TestBackupKey;
        await WaitUntilAsync(() => data.RestoreKeyInput == TestBackupKey);
        Assert.True(validate.IsEnabled);
        window.Close();
    });

    [Fact]
    public async Task DataManagement_ExportsBackupAndStagesRestoreBehindConfirmation()
    {
        var maintenance = new RecordingMaintenanceService();
        var backupPath = Path.Combine(
            TempArtifactDirectory.CreatePath("backup-export"),
            "aiassistant-backup-test.zip");
        var restorePath = Path.Combine(
            TempArtifactDirectory.CreatePath("backup-restore"),
            "aiassistant-restore-test.zip");
        var viewModel = new DataManagementViewModel(
            new FakeDataDeletionService(),
            maintenance: maintenance)
        {
            SaveFilePicker = new FakeSaveFilePicker(backupPath),
            OpenFilePicker = new FakeOpenFilePicker(restorePath)
        };

        // Export first generates a key and waits for the user to save it; nothing is written yet.
        await viewModel.BackupCommand.ExecuteAsync(null);
        Assert.True(viewModel.IsAwaitingBackupKey);
        Assert.Null(maintenance.BackupPath);
        Assert.False(string.IsNullOrWhiteSpace(viewModel.PendingBackupKey));

        viewModel.BackupKeyConfirmed = true;
        await viewModel.ConfirmBackupCommand.ExecuteAsync(null);
        Assert.Equal(backupPath, maintenance.BackupPath);
        Assert.Equal(TestBackupKey, maintenance.BackupKey);
        Assert.True(viewModel.BackupExportCompleted);
        Assert.Contains("已导出加密备份", viewModel.BackupStatusMessage, StringComparison.Ordinal);

        // The same command then closes the key panel.
        await viewModel.ConfirmBackupCommand.ExecuteAsync(null);
        Assert.False(viewModel.IsAwaitingBackupKey);

        // First click picks the archive and asks for its key; nothing is staged yet.
        await viewModel.RestoreCommand.ExecuteAsync(null);
        Assert.True(viewModel.IsAwaitingRestoreKey);
        Assert.False(viewModel.HasPendingRestore);
        Assert.Null(maintenance.StagedPath);

        viewModel.RestoreKeyInput = TestBackupKey;
        await viewModel.ValidateRestoreKeyCommand.ExecuteAsync(null);
        Assert.Equal(restorePath, maintenance.StagedPath);
        Assert.Equal(TestBackupKey, maintenance.StagedKey);
        Assert.True(viewModel.HasPendingRestore);
        Assert.False(viewModel.RestartAvailable);
        Assert.Contains("aiassistant-restore-test.zip", viewModel.PendingText, StringComparison.Ordinal);

        // The danger confirmation commits the already validated staging.
        await viewModel.RestoreCommand.ExecuteAsync(null);
        Assert.True(maintenance.Committed);
        Assert.False(viewModel.HasPending);
        Assert.True(viewModel.RestartAvailable);
        Assert.Contains("重启后", viewModel.BackupStatusMessage, StringComparison.Ordinal);

        var restarted = false;
        viewModel.RestartRequested += (_, _) => restarted = true;
        viewModel.RestartCommand.Execute(null);
        Assert.True(restarted);

        // Changing your mind must stop the staged restore from replacing data on the next start.
        await viewModel.CancelStagedRestoreCommand.ExecuteAsync(null);
        Assert.True(maintenance.Discarded);
        Assert.False(viewModel.RestartAvailable);
        Assert.Contains("已取消", viewModel.BackupStatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DataManagement_WrongBackupKeyExplainsFailure()
    {
        var maintenance = new RecordingMaintenanceService
        {
            StageRestoreFailure = new StorageAuthenticationException("Backup key is incorrect.")
        };
        var viewModel = new DataManagementViewModel(new FakeDataDeletionService(), maintenance: maintenance)
        {
            OpenFilePicker = new FakeOpenFilePicker(Path.Combine(
                TempArtifactDirectory.CreatePath("wrong-backup-key"),
                "aiassistant-backup.zip"))
        };

        await viewModel.RestoreCommand.ExecuteAsync(null);
        Assert.True(viewModel.IsAwaitingRestoreKey);

        viewModel.RestoreKeyInput = "WRONG-KEY";
        await viewModel.ValidateRestoreKeyCommand.ExecuteAsync(null);
        Assert.True(viewModel.IsAwaitingRestoreKey);
        Assert.False(viewModel.HasPendingRestore);
        Assert.Contains("密钥不正确", viewModel.BackupErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DataManagement_SavesRetentionPolicyAndRunsSweep()
    {
        var retention = new RecordingRetentionService();
        var store = new RecordingRetentionSettingsStore(RetentionSettings.Default);
        var viewModel = new DataManagementViewModel(
            new FakeDataDeletionService(),
            retention: retention,
            retentionSettings: new RetentionSettingsUseCase(store));

        Assert.Equal(30, viewModel.MediaRetentionDays);
        Assert.Contains("媒体保留 30 天", viewModel.RetentionPolicyText, StringComparison.Ordinal);
        Assert.Contains("命令音频保留 7 天", viewModel.RetentionPolicyText, StringComparison.Ordinal);

        viewModel.MediaRetentionDays = 14;
        viewModel.CommandAudioRetentionDays = 3;
        viewModel.MaxStorageGigabytes = 20;
        await viewModel.SaveRetentionCommand.ExecuteAsync(null);

        Assert.Equal(14, store.Settings.MediaRetentionDays);
        Assert.Equal(3, store.Settings.CommandAudioRetentionDays);
        Assert.Equal(20, store.Settings.MaxStorageGigabytes);
        // The delete card must not repeat concrete windows; only the retention card owns them.
        Assert.Contains("保留与清理", viewModel.RetentionNotice, StringComparison.Ordinal);
        Assert.DoesNotContain("14 天", viewModel.RetentionNotice, StringComparison.Ordinal);
        Assert.DoesNotContain("20 GB", viewModel.RetentionNotice, StringComparison.Ordinal);
        Assert.Contains("20 GB", viewModel.RetentionPolicyText, StringComparison.Ordinal);
        // Saving a lowered cap sweeps immediately so the write gate does not start rejecting blobs.
        Assert.Equal(1, retention.SweepCount);

        retention.NextPurged = 4;
        await viewModel.RunRetentionSweepCommand.ExecuteAsync(null);
        Assert.Equal(2, retention.SweepCount);
        Assert.Contains("4 个", viewModel.RetentionStatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public Task DataManagement_RequiresTwoStepsBeforeDeleting() => RunInHeadlessSession(async () =>
    {
        var deletion = new FakeDataDeletionService();
        var viewModel = new DataManagementViewModel(deletion);

        await viewModel.DeleteDateCommand.ExecuteAsync(null);
        Assert.True(viewModel.HasPending);
        Assert.Equal(0, deletion.Calls);
        Assert.Contains("再次点击", viewModel.PendingText, StringComparison.Ordinal);
        Assert.Equal("确认删除", viewModel.DeleteDateButtonText);

        await viewModel.DeleteDateCommand.ExecuteAsync(null);
        Assert.False(viewModel.HasPending);
        Assert.Equal(1, deletion.Calls);
        Assert.Contains("已删除", viewModel.DeleteStatusMessage, StringComparison.Ordinal);
    });

    [Fact]
    public Task FullWindow_DataDeletionRequiresTwoStepConfirmation() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateShell(out var data);
        await shell.InitializeAsync();
        var window = CreateSettingsWindow(shell, SettingsCategory.Data);
        await WaitUntilAsync(() => HasButton(window, "删除该日数据"));
        Click(window, "删除该日数据");
        await WaitUntilAsync(() => data.HasPending);
        Assert.True(HasButton(window, "确认删除"));

        Click(window, "确认删除");
        await WaitUntilAsync(() => !data.HasPending);
        Assert.Contains("已删除", data.DeleteStatusMessage, StringComparison.Ordinal);
        window.Close();
    });

    /// <summary>Heading of the nearest card that contains the control.</summary>
    private static string OwningCardTitle(Control control) =>
        control.GetVisualAncestors()
            .OfType<Border>()
            .Select(border => border.GetVisualDescendants().OfType<TextBlock>()
                .Select(text => text.Text)
                .FirstOrDefault(text => text is "删除本地数据" or "数据备份与恢复" or "保留与清理"))
            .FirstOrDefault(title => title is not null) ?? string.Empty;

    private static bool HasButton(Window window, string text) =>
        window.GetVisualDescendants().OfType<Button>()
            .Any(button => string.Equals(button.Content?.ToString(), text, StringComparison.Ordinal));

    private static Button ButtonByText(Window window, string text) =>
        window.GetVisualDescendants().OfType<Button>()
            .First(button => string.Equals(button.Content?.ToString(), text, StringComparison.Ordinal));

    private static bool HasTextBox(Window window, string name) =>
        window.GetVisualDescendants().OfType<TextBox>()
            .Any(control => string.Equals(AutomationProperties.GetName(control), name, StringComparison.Ordinal));

    private static TextBox TextBoxByName(Window window, string name) =>
        window.GetVisualDescendants().OfType<TextBox>()
            .First(control => string.Equals(AutomationProperties.GetName(control), name, StringComparison.Ordinal));

    /// <summary>Real pointer click at the control's position, falling back to the bound command.</summary>
    private static void Click(Window window, string buttonText)
    {
        var button = ButtonByText(window, buttonText);
        var point = button.Bounds.Width > 0
            ? button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)
            : null;
        if (point is not null)
        {
            window.MouseDown(point.Value, MouseButton.Left);
            window.MouseUp(point.Value, MouseButton.Left);
        }
        else
        {
            button.Command?.Execute(button.CommandParameter);
        }
    }

    [Fact]
    public async Task ModelConfigEditor_PassesWriteOnlyApiKeyAndKeepsHintsInSync()
    {
        var admin = new RecordingModelConfigurationAdmin();
        var editor = new ModelConfigurationEditorViewModel(admin)
        {
            ChatApiKey = "sk-chat-123",
            EmbeddingApiKey = "sk-embed-456"
        };

        await editor.SaveModelConfigurationCommand.ExecuteAsync(null);

        Assert.NotNull(admin.Saved);
        Assert.Equal("sk-chat-123", admin.Saved!.Chat.ApiKey);
        Assert.Equal("sk-embed-456", admin.Saved.Embedding.ApiKey);
        Assert.Equal(string.Empty, editor.ChatApiKey);
        Assert.Equal(string.Empty, editor.EmbeddingApiKey);
        Assert.Contains("chat-endpoint-key", editor.ChatApiKeyHint, StringComparison.Ordinal);
        Assert.Contains("embedding-endpoint-key", editor.EmbeddingApiKeyHint, StringComparison.Ordinal);
        Assert.Contains("正在重启应用", editor.ModelConfigStatus, StringComparison.Ordinal);
    }

    [Fact]
    public void ModelConfigEditor_SwitchingTierClearsAnAddressTheTierRejects()
    {
        var editor = new ModelConfigurationEditorViewModel(new RecordingModelConfigurationAdmin());
        Assert.Equal("http://127.0.0.1:11434", editor.ChatBaseUrl);

        // Local → public must not keep a loopback address on a remote tier; the field is cleared
        // instead of being filled with a runtime the user may not have installed.
        editor.ChatTier = editor.TierOptions.First(option => option.Value == "PublicCloud");
        Assert.Equal(string.Empty, editor.ChatBaseUrl);

        // A real user URL survives tier switches.
        editor.ChatBaseUrl = "https://api.deepseek.com";
        editor.ChatTier = editor.TierOptions.First(option => option.Value == "CorporateIntranet");
        Assert.Equal("https://api.deepseek.com", editor.ChatBaseUrl);

        // Remote → local clears the https address rather than substituting a default.
        editor.ChatTier = editor.TierOptions.First(option => option.Value == "LocalOffline");
        Assert.Equal(string.Empty, editor.ChatBaseUrl);
    }

    [Fact]
    public void ModelConfigEditor_PresetFillsEndpointButNeverTheModelName()
    {
        var editor = new ModelConfigurationEditorViewModel(new UnconfiguredModelConfigurationAdmin());

        editor.SelectedPreset = editor.PresetOptions.First(option =>
            option.Label.StartsWith("Ollama", StringComparison.Ordinal));

        Assert.Equal("LocalOffline", editor.ChatTier.Value);
        Assert.Equal("http://127.0.0.1:11434", editor.ChatBaseUrl);
        Assert.Equal(string.Empty, editor.ChatModel);
        Assert.Contains("gemma", editor.ChatModelPlaceholder, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ModelConfigEditor_ChatOnlySave_SendsNoEmbeddingModelOrEndpoint()
    {
        var admin = new RecordingModelConfigurationAdmin();
        var editor = new ModelConfigurationEditorViewModel(admin)
        {
            EmbeddingEnabled = false
        };

        await editor.SaveModelConfigurationCommand.ExecuteAsync(null);

        Assert.NotNull(admin.Saved);
        Assert.Equal(string.Empty, admin.Saved!.Embedding.Model);
        Assert.Equal(editor.ChatBaseUrl, admin.Saved.Embedding.BaseUrl);
    }

    [Fact]
    public async Task ModelConfigEditor_EnabledEmbeddingWithoutModel_RefusesSaveAndTest()
    {
        var admin = new RecordingModelConfigurationAdmin();
        var tester = new FakeConnectionTester(new ModelConnectionTestResult(true, false, [], "不应调用"));
        var editor = new ModelConfigurationEditorViewModel(admin, connectionTester: tester)
        {
            EmbeddingEnabled = true,
            EmbeddingModel = string.Empty
        };

        await editor.SaveModelConfigurationCommand.ExecuteAsync(null);
        Assert.Null(admin.Saved);
        Assert.Contains("向量模型名为空", editor.ModelConfigStatus, StringComparison.Ordinal);

        await editor.TestConnectionCommand.ExecuteAsync(null);
        Assert.Contains("向量模型名为空", editor.ConnectionTestStatus, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ModelConfigEditor_TestConnection_ShowsResultAndUsesDraftValues()
    {
        var tester = new FakeConnectionTester(new ModelConnectionTestResult(
            true,
            false,
            ["chat-model"],
            "对话连接成功（12 ms）。"));
        var editor = new ModelConfigurationEditorViewModel(
            new RecordingModelConfigurationAdmin(),
            connectionTester: tester);

        await editor.TestConnectionCommand.ExecuteAsync(null);

        Assert.Contains("对话连接成功", editor.ConnectionTestStatus, StringComparison.Ordinal);
        Assert.False(editor.IsTestingConnection);
        Assert.NotNull(tester.Candidate);
        Assert.Equal(editor.ChatBaseUrl, tester.Candidate!.Chat.BaseUrl);
        Assert.Equal(editor.ChatModel, tester.Candidate.Chat.Model);
    }

    [Fact]
    public void ModelConfigEditor_ReportRestartFailure_ReplacesTheRestartStatus()
    {
        var editor = new ModelConfigurationEditorViewModel(new RecordingModelConfigurationAdmin());

        editor.ReportRestartFailure("自动重启失败：请手动重新打开应用。");

        Assert.Contains("自动重启失败", editor.ModelConfigStatus, StringComparison.Ordinal);
    }

    [Fact]
    public Task Diagnostics_ShowsRuntimeResourceSample() => RunInHeadlessSession(async () =>
    {
        var probe = new FakeRuntimeResourceProbe(new RuntimeResourceSnapshot(
            CpuPercent: 12.5,
            WorkingSetBytes: 256L * 1024 * 1024,
            DataDirectoryBytes: 1024L * 1024 * 1024,
            DataDirectoryGrowthBytes: 2L * 1024 * 1024,
            DiskFreeBytes: 50L * 1024 * 1024 * 1024,
            SampledAtUtc: DateTimeOffset.UtcNow));
        using var viewModel = new DiagnosticsViewModel(
            new DiagnosticsUseCase(
                new ActionCapabilityProvider(),
                new FakeMaintenanceService(),
                new FakeCaptureCoordinator(),
                new TwentyJobsQueue()),
            resourceProbe: probe);

        await WaitUntilAsync(() => viewModel.HasRuntimeResource);

        Assert.Contains("CPU 12.5%", viewModel.RuntimeResourceText, StringComparison.Ordinal);
        Assert.Contains("内存 256.0 MB", viewModel.RuntimeResourceText, StringComparison.Ordinal);
        Assert.Contains("磁盘剩余 50.00 GB", viewModel.RuntimeResourceText, StringComparison.Ordinal);
    });

    [Fact]
    public Task Settings_ShowsVectorRebuildProgress() => RunInHeadlessSession(async () =>
    {
        var progress = new FakeVectorRebuildProgressSource();
        using var viewModel = new SettingsViewModel(vectorRebuildProgress: progress);

        progress.Raise(new VectorRebuildProgress(
            VectorRebuildStage.Embedding,
            120,
            "已处理 120 条",
            50));

        Assert.True(viewModel.HasVectorRebuildStatus);
        Assert.Contains("已处理 120 条", viewModel.VectorRebuildStatus, StringComparison.Ordinal);
        Assert.Contains("50%", viewModel.VectorRebuildStatus, StringComparison.Ordinal);

        progress.Raise(new VectorRebuildProgress(
            VectorRebuildStage.Failed,
            0,
            "失败",
            Error: "endpoint down"));

        Assert.Contains("暂时使用关键词", viewModel.VectorRebuildStatus, StringComparison.Ordinal);
        await Task.CompletedTask;
    });

    [Fact]
    public void ModelConfigEditor_PublicCloudConsent_RequiresAcknowledgementAndRevokesImmediately()
    {
        var consent = new FakePublicCloudConsentAdmin();
        var editor = new ModelConfigurationEditorViewModel(new RecordingModelConfigurationAdmin(), consent);

        Assert.False(editor.HasPublicCloudConsentSurface);
        Assert.False(editor.CanGrantPublicCloudConsent);

        editor.ChatTier = editor.TierOptions.First(option => option.Value == "PublicCloud");
        Assert.True(editor.HasPublicCloudConsentSurface);
        Assert.Contains("尚未授权", editor.PublicCloudConsentStatus, StringComparison.Ordinal);

        // A stray click without the acknowledgement must not grant anything.
        editor.GrantPublicCloudConsentCommand.Execute(null);
        Assert.False(consent.IsGranted);

        editor.PublicCloudConsentAcknowledged = true;
        Assert.True(editor.CanGrantPublicCloudConsent);
        editor.GrantPublicCloudConsentCommand.Execute(null);

        Assert.True(consent.IsGranted);
        Assert.True(editor.IsPublicCloudConsentGranted);
        Assert.False(editor.PublicCloudConsentAcknowledged);
        Assert.Contains("已授权本会话", editor.PublicCloudConsentStatus, StringComparison.Ordinal);
        Assert.True(editor.HasConsentHistory);
        Assert.Single(editor.ConsentHistory);
        Assert.Equal("授予", editor.ConsentHistory[0].ActionText);
        Assert.Contains("本会话已授权", editor.DataMapModelDestinationText, StringComparison.Ordinal);

        editor.RevokePublicCloudConsentCommand.Execute(null);
        Assert.False(consent.IsGranted);
        Assert.Contains("尚未授权", editor.PublicCloudConsentStatus, StringComparison.Ordinal);
        Assert.Equal(2, editor.ConsentHistory.Count);
        Assert.Equal("撤销", editor.ConsentHistory[0].ActionText);
        Assert.Contains("未授权", editor.DataMapModelDestinationText, StringComparison.Ordinal);
    }

    [Fact]
    public void ModelConfigEditor_FreshInstall_ShowsNoPrefilledAddress()
    {
        var editor = new ModelConfigurationEditorViewModel(new UnconfiguredModelConfigurationAdmin());

        Assert.Equal(string.Empty, editor.ChatBaseUrl);
        Assert.Equal(string.Empty, editor.EmbeddingBaseUrl);
        Assert.Contains("尚未配置模型", editor.ModelConfigStatus, StringComparison.Ordinal);
        // The source of the values is not user-facing information any more.
        Assert.DoesNotContain("models.json", editor.ModelConfigStatus, StringComparison.Ordinal);
    }

    private sealed class RecordingModelConfigurationAdmin : IModelConfigurationAdmin
    {
        private string? _chatSecret;
        private string? _embeddingSecret;

        public ModelConfigurationView? Saved { get; private set; }

        public ModelConfigurationView Current => new(
            new ModelEndpointView("http://127.0.0.1:11434", "gemma4:12b", "LocalOffline", ApiKeySecret: _chatSecret),
            new ModelEndpointView("http://127.0.0.1:11434", "embeddinggemma-2:740m", "LocalOffline", ApiKeySecret: _embeddingSecret));

        public Task SaveAsync(ModelConfigurationView update, CancellationToken ct)
        {
            Saved = update;
            if (update.Chat.ApiKey is { Length: > 0 })
            {
                _chatSecret = "chat-endpoint-key";
            }

            if (update.Embedding.ApiKey is { Length: > 0 })
            {
                _embeddingSecret = "embedding-endpoint-key";
            }

            return Task.CompletedTask;
        }
    }

    private sealed class OnboardingCapabilityProvider(params CapabilityState[] capabilities) : ICapabilityProvider
    {
        public string PlatformName => "Onboarding test platform";

        public IReadOnlyList<CapabilityState> GetCapabilities() => capabilities;
    }

    private sealed class FakeReportProgressSource : IReportProgressSource
    {
        public event EventHandler<ReportProgress>? ProgressChanged;

        public void Raise(ReportProgress progress) => ProgressChanged?.Invoke(this, progress);
    }

    private sealed class FakeRuntimeResourceProbe(RuntimeResourceSnapshot sample) : IRuntimeResourceProbe
    {
        public Task<RuntimeResourceSnapshot> SampleAsync(CancellationToken ct = default) =>
            Task.FromResult(sample);
    }

    private sealed class FakeVectorRebuildProgressSource : IVectorRebuildProgressSource
    {
        public event EventHandler<VectorRebuildProgress>? ProgressChanged;

        public void Raise(VectorRebuildProgress progress) => ProgressChanged?.Invoke(this, progress);
    }

    private sealed class FakeNotificationService : IDesktopNotificationService
    {
        private readonly object _sync = new();

        public List<DesktopNotification> Sent { get; } = [];

        public Task NotifyAsync(DesktopNotification notification, CancellationToken ct = default)
        {
            lock (_sync)
            {
                Sent.Add(notification);
            }

            return Task.CompletedTask;
        }
    }

    private sealed class FakeConnectionTester(ModelConnectionTestResult result) : IModelConnectionTester
    {
        public ModelConfigurationView? Candidate { get; private set; }

        public Task<ModelConnectionTestResult> TestAsync(
            ModelConfigurationView candidate,
            CancellationToken ct = default)
        {
            Candidate = candidate;
            return Task.FromResult(result);
        }
    }

    private sealed class PublicCloudModelsAdmin : IModelConfigurationAdmin
    {
        public ModelConfigurationView Current => new(
            new ModelEndpointView("https://api.example.com/v1", "cloud-chat", "PublicCloud"),
            new ModelEndpointView("https://api.example.com/v1", "cloud-embed", "PublicCloud"));

        public Task SaveAsync(ModelConfigurationView update, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FakePublicCloudConsentAdmin : IPublicCloudConsentAdmin
    {
        private readonly List<PublicCloudConsentAuditEntry> _history = [];

        public bool IsGranted { get; private set; }

        public DateTimeOffset? ConfirmedAtUtc { get; private set; }

        public string? Confirmation { get; private set; }

        public IReadOnlyList<PublicCloudConsentAuditEntry> History => _history;

        public event EventHandler? Changed;

        public void Grant(string confirmation)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(confirmation);
            IsGranted = true;
            Confirmation = confirmation;
            ConfirmedAtUtc = new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);
            _history.Insert(0, new PublicCloudConsentAuditEntry(ConfirmedAtUtc.Value, true, confirmation));
            Changed?.Invoke(this, EventArgs.Empty);
        }

        public void Revoke()
        {
            IsGranted = false;
            Confirmation = null;
            ConfirmedAtUtc = null;
            _history.Insert(
                0,
                new PublicCloudConsentAuditEntry(
                    new DateTimeOffset(2026, 12, 7, 9, 5, 0, TimeSpan.Zero),
                    false,
                    "测试撤销"));
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Mirrors a fresh installation: no models.json, no model variables, empty endpoints.</summary>
    private sealed class UnconfiguredModelConfigurationAdmin : IModelConfigurationAdmin
    {
        public ModelConfigurationView Current => new(
            new ModelEndpointView(string.Empty, string.Empty, "LocalOffline"),
            new ModelEndpointView(string.Empty, string.Empty, "LocalOffline"))
        {
            IsConfigured = false
        };

        public Task SaveAsync(ModelConfigurationView update, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class RecordingScheduleSettingsStore(ReportScheduleSettings initial) : IReportScheduleSettingsStore
    {
        public ReportScheduleSettings Settings { get; private set; } = initial;

        public ReportScheduleSettings Load() => Settings;

        public Task SaveAsync(ReportScheduleSettings settings, CancellationToken ct)
        {
            Settings = settings;
            return Task.CompletedTask;
        }
    }

    private static ShellViewModel CreateShellWithVoice(
        VoiceControlViewModel voice,
        ReportScheduleSettingsUseCase? scheduleSettings = null,
        DataManagementViewModel? data = null)
    {
        var repository = new InMemoryEventRepository();
        var clock = new SystemClock();
        var coordinator = new FakeCaptureCoordinator();
        var diagnostics = new DiagnosticsUseCase(
            new FakeCapabilityProvider(),
            new FakeMaintenanceService(),
            coordinator,
            new FakeReportJobQueue());
        return new ShellViewModel(
            new TimelineViewModel(new TimelineUseCase(repository, new FakeMediaStore(), clock)),
            new CaptureControlViewModel(
                new CaptureControlUseCase(coordinator, new FakeAutoStartService()),
                new FakePrivacyChannelControl()),
            new DiagnosticsViewModel(diagnostics),
            new ReportsViewModel(
                new ReportUseCase(new FakeReportJobQueue(), new FakeReportRepository(), clock),
                TempArtifactDirectory.CreatePath("reports-ui"),
                scheduleSettings: scheduleSettings),
            voice: voice,
            voiceNavigation: null,
            search: null,
            data: data ?? new DataManagementViewModel(new FakeDataDeletionService()));
    }


}
