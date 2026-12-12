using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Desktop;
using AiAssistant.Desktop.Dialogs;
using AiAssistant.Desktop.ViewModels;
using AiAssistant.Desktop.Views;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AiAssistant.Diagnostics.Host.UiE2E;

/// <summary>
/// Real-platform UI E2E: drives the actual Avalonia window (real X11/Wayland backend, real Skia
/// rendering, real theme and tray) through a full user journey — timeline, evidence search,
/// evidence QA with the real model, weekly/daily reports, pause/blacklist, voice, diagnostics,
/// theme switch and data deletion — rendering the window to PNG after every step and writing a
/// pass/fail report. Enabled with <c>--ui-e2e</c>; exits 0 on success.
///
/// This complements the Avalonia.Headless tests: those prove the view-model wiring, while this
/// proves the app really starts on the target desktop, paints the expected UI and that the
/// capture → embedding → model → report pipeline works end-to-end inside the real window.
/// </summary>
public static class UiE2ERunner
{
    private static readonly string[] ReportExportExtensions = ["svg", "png", "pdf", "json"];

    /// <summary>Stats keys a client-facing export must never carry.</summary>
    private static readonly string[] ClientViewForbiddenKeys = ["AppCounts", "Evidence", "Citations"];

    private sealed record StepResult(string Name, bool Passed, bool Skipped, string Detail, string? Screenshot);

    public static async Task<int> RunAsync(
        MainWindow window,
        ShellViewModel shell,
        Task<Exception?> initialization,
        Action<int> shutdown,
        string outputRoot)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(shell);
        ArgumentNullException.ThrowIfNull(initialization);
        ArgumentNullException.ThrowIfNull(shutdown);

        var directory = Path.Combine(outputRoot, $"ui-{TimeProvider.System.GetLocalNow().LocalDateTime:yyyyMMdd-HHmmss}");
        Directory.CreateDirectory(directory);
        var steps = new List<StepResult>();
        var index = 0;

        async Task StepAsync(string name, Func<Task<string?>> action)
        {
            index++;
            try
            {
                var detail = await action();
                await SettleAsync(window);
                var shot = TryRender(window, Path.Combine(directory, $"{index:00}-{Slug(name)}.png"));
                steps.Add(new StepResult(name, true, false, detail ?? "ok", shot));
            }
            catch (SkipStepException ex)
            {
                await SettleAsync(window);
                var shot = TryRender(window, Path.Combine(directory, $"{index:00}-{Slug(name)}.png"));
                steps.Add(new StepResult(name, true, true, ex.Message, shot));
            }
            catch (Exception ex)
            {
                await SettleAsync(window);
                var shot = TryRender(window, Path.Combine(directory, $"{index:00}-{Slug(name)}.png"));
                steps.Add(new StepResult(name, false, false, $"{ex.GetType().Name}: {ex.Message}", shot));
            }
        }

        var initError = await WaitAsync(initialization, TimeSpan.FromSeconds(60));
        steps.Add(initError is null
            ? new StepResult("Shell 初始化完成", true, false, "InitializeAsync 返回", null)
            : new StepResult("Shell 初始化完成", false, false, initError.GetType().Name, null));

        await StepAsync("窗口真实显示且标题正确", () =>
        {
            if (!window.IsVisible)
            {
                throw new InvalidOperationException("主窗口未显示");
            }

            if (!string.Equals(window.Title, "时光 · AI 个人活动追踪助手", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"标题不符：{window.Title}");
            }

            if (window.Icon is null)
            {
                throw new InvalidOperationException("窗口图标为空");
            }

            return Task.FromResult<string?>(
                $"title={window.Title} size={window.ClientSize.Width:0}x{window.ClientSize.Height:0} icon=ok");
        });

        await StepAsync("N1 首启向导：权限步骤", async () =>
        {
            var onboarding = shell.Onboarding ?? throw new InvalidOperationException("首启向导未装配");
            if (!shell.IsOnboardingVisible || !onboarding.IsPermissionsStep)
            {
                throw new InvalidOperationException($"首启向导未从权限步骤开始：visible={shell.IsOnboardingVisible} step={onboarding.CurrentStepIndex}");
            }

            // Capture is deliberately deferred until privacy is accepted; the status bar must say
            // so instead of claiming "正在本机采集" while nothing is being recorded.
            if (!shell.CaptureStatus.Contains("尚未开始", StringComparison.Ordinal) ||
                shell.CaptureStatus.Contains("正在本机采集", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"首启期间采集状态不真实：{shell.CaptureStatus}");
            }

            await WaitAsync(onboarding.NextCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            await WaitUntilAsync(() => onboarding.IsModelStep, TimeSpan.FromSeconds(10), "未进入模型步骤");
            return $"step={onboarding.CurrentStepIndex} title={onboarding.StepTitle} status={shell.CaptureStatus}";
        });

        await StepAsync("N1 首启向导：模型步骤", async () =>
        {
            var onboarding = shell.Onboarding ?? throw new InvalidOperationException("首启向导未装配");
            var config = shell.Settings.ModelConfig;
            if (string.IsNullOrWhiteSpace(config.ChatModel))
            {
                throw new InvalidOperationException("模型步骤没有读取到隔离数据目录中的模型名");
            }

            await WaitAsync(onboarding.NextCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            await WaitUntilAsync(() => onboarding.IsPrivacyStep, TimeSpan.FromSeconds(10), "未进入隐私步骤");
            return $"step={onboarding.CurrentStepIndex} model={config.ChatModel}";
        });

        await StepAsync("N1 首启向导：隐私确认并完成", async () =>
        {
            var onboarding = shell.Onboarding ?? throw new InvalidOperationException("首启向导未装配");
            onboarding.PrivacyAcknowledged = true;
            await WaitAsync(onboarding.NextCommand.ExecuteAsync(null), TimeSpan.FromSeconds(30));
            await WaitUntilAsync(() => onboarding.IsDoneStep, TimeSpan.FromSeconds(10), "隐私确认后未进入完成步骤");
            await WaitAsync(onboarding.FinishCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            await WaitUntilAsync(() => !shell.IsOnboardingVisible, TimeSpan.FromSeconds(10), "首启向导未关闭");
            if (!shell.CaptureStatus.Contains("正在本机采集", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"完成首启后采集状态未更新：{shell.CaptureStatus}");
            }

            return $"state={onboarding.State} capture={shell.CaptureStatus}";
        });

        await StepAsync("回归：真实按键切换工作区与侧栏", async () =>
        {
            // Routed key events go through the window KeyBindings, the same path a physical key uses.
            await RaiseKeyAsync(window, Key.D2, KeyModifiers.Control);
            await WaitUntilAsync(
                () => shell.SelectedWorkspaceIndex == (int)WorkspaceKind.Search,
                TimeSpan.FromSeconds(10),
                "Ctrl+2 未切到检索工作区");
            await RaiseKeyAsync(window, Key.D3, KeyModifiers.Control);
            await WaitUntilAsync(
                () => shell.SelectedWorkspaceIndex == (int)WorkspaceKind.Reports,
                TimeSpan.FromSeconds(10),
                "Ctrl+3 未切到日报工作区");
            await RaiseKeyAsync(window, Key.D1, KeyModifiers.Control);
            await WaitUntilAsync(
                () => shell.SelectedWorkspaceIndex == (int)WorkspaceKind.Timeline,
                TimeSpan.FromSeconds(10),
                "Ctrl+1 未切回时间线");

            var collapsed = shell.IsSidebarCollapsed;
            await RaiseKeyAsync(window, Key.B, KeyModifiers.Control);
            await WaitUntilAsync(
                () => shell.IsSidebarCollapsed != collapsed,
                TimeSpan.FromSeconds(10),
                "Ctrl+B 未切换侧栏");
            await RaiseKeyAsync(window, Key.B, KeyModifiers.Control);
            await WaitUntilAsync(
                () => shell.IsSidebarCollapsed == collapsed,
                TimeSpan.FromSeconds(10),
                "Ctrl+B 未恢复侧栏");

            // Ctrl+F must both switch pages and move the caret into the query box. The workspace
            // content is realized on the next layout pass, so wait for the box before checking focus.
            await RaiseKeyAsync(window, Key.F, KeyModifiers.Control);
            await WaitUntilAsync(
                () => shell.SelectedWorkspaceIndex == (int)WorkspaceKind.Search &&
                      window.GetVisualDescendants().OfType<TextBox>().Any(box =>
                          string.Equals(
                              AutomationProperties.GetName(box),
                              "检索关键词或问题",
                              StringComparison.Ordinal) &&
                          box.IsFocused),
                TimeSpan.FromSeconds(10),
                "Ctrl+F 未聚焦检索输入框");
            return "ctrl+1/2/3, ctrl+b, ctrl+f";
        });

        await StepAsync("回归：Shift+F1 打开诊断窗口", async () =>
        {
            await RaiseKeyAsync(window, Key.F1, KeyModifiers.Shift);
            DiagnosticsWindow? diagnostics = null;
            await WaitUntilAsync(
                () => (diagnostics = FindOpenWindow<DiagnosticsWindow>()) is not null,
                TimeSpan.FromSeconds(10),
                "Shift+F1 未打开诊断窗口");
            diagnostics!.Close();
            await WaitUntilAsync(
                () => FindOpenWindow<DiagnosticsWindow>() is null,
                TimeSpan.FromSeconds(10),
                "诊断窗口未关闭");
            return "shift+f1=open";
        });

        await StepAsync("N2 模型配置：测试连接", async () =>
        {
            shell.ShowSettings(SettingsCategory.Model);
            var config = shell.Settings.ModelConfig;
            if (!config.CanTestConnection)
            {
                throw new InvalidOperationException("测试连接不可用");
            }

            await WaitAsync(config.TestConnectionCommand.ExecuteAsync(null), TimeSpan.FromSeconds(180));
            if (string.IsNullOrWhiteSpace(config.ConnectionTestStatus) ||
                config.ConnectionTestStatus.Contains("失败", StringComparison.Ordinal) ||
                config.ConnectionTestStatus.Contains("未完成", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"连接测试未通过：{config.ConnectionTestStatus}");
            }

            return $"model={config.ChatModel} status={config.ConnectionTestStatus}";
        });

        await StepAsync("N4 暂停/恢复并更新数据边界", async () =>
        {
            shell.ShowSettings(SettingsCategory.Capture);
            if (!shell.Capture.IsPaused)
            {
                await WaitAsync(shell.Capture.TogglePauseCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            }

            if (!shell.Capture.IsPaused || !shell.CaptureStatus.Contains("已暂停", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"暂停状态未生效：{shell.CaptureStatus}");
            }

            if (string.IsNullOrWhiteSpace(shell.DataBoundaryStatus))
            {
                throw new InvalidOperationException("顶栏数据边界为空");
            }

            await WaitAsync(shell.Capture.TogglePauseCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            if (shell.Capture.IsPaused || !shell.CaptureStatus.Contains("正在本机采集", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"恢复状态未生效：{shell.CaptureStatus}");
            }

            return $"boundary={shell.DataBoundaryStatus}";
        });

        await StepAsync("N4 自定义黑名单保存", async () =>
        {
            var lines = (shell.Capture.BlacklistText ?? string.Empty)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            if (!lines.Contains("E2E-Secret-App", StringComparer.Ordinal))
            {
                lines.Add("E2E-Secret-App");
            }

            shell.Capture.BlacklistText = string.Join('\n', lines);
            await WaitAsync(shell.Capture.SaveBlacklistCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            if (!shell.Capture.BlacklistStatusMessage.Contains("保存", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"黑名单保存失败：{shell.Capture.BlacklistStatusMessage}");
            }

            return $"lines={lines.Count} status={shell.Capture.BlacklistStatusMessage}";
        });

        var capturedMediaCount = 0;
        await StepAsync("N10 采集快照", async () =>
        {
            var snapshot = shell.Capture.CaptureSnapshotCommand.ExecuteAsync(null);
            // On Wayland the first capture opens the desktop portal's "share your screen" dialog.
            // An unattended E2E host cannot answer it, and the portal holds the request open until
            // it times out. Do not fail the product for an environment permission we cannot grant.
            try
            {
                await snapshot.WaitAsync(TimeSpan.FromSeconds(12));
            }
            catch (TimeoutException)
            {
                if (OperatingSystem.IsLinux())
                {
                    throw new SkipStepException(
                        "立即快照在等待 xdg-desktop-portal 屏幕共享授权；无人值守 E2E 无法确认该对话框。");
                }

                throw new InvalidOperationException("立即快照未在 12 秒内完成");
            }
            if (shell.Capture.CaptureStatusMessage.Contains("失败", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(shell.Capture.CaptureStatusMessage);
            }

            // A manual snapshot must reach the encrypted media store when Screen Recording is
            // actually granted. The later date purge removes today's media, so assert it here.
            await shell.Diagnostics.RefreshAsync();
            var screenCaptureAvailable = shell.Diagnostics.Capabilities.Any(item =>
                string.Equals(item.KindText, "屏幕采集", StringComparison.Ordinal) &&
                string.Equals(item.StatusText, "可用", StringComparison.Ordinal));
            if (screenCaptureAvailable)
            {
                var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
                do
                {
                    capturedMediaCount = ParseEncryptedMediaCount(shell.Diagnostics.DatabaseText);
                    if (capturedMediaCount > 0)
                    {
                        break;
                    }

                    await Task.Delay(500);
                    await shell.Diagnostics.RefreshAsync();
                }
                while (DateTimeOffset.UtcNow < deadline);
            }

            if (screenCaptureAvailable && capturedMediaCount <= 0)
            {
                throw new InvalidOperationException(
                    $"屏幕采集可用但快照没有加密媒体：{shell.Diagnostics.DatabaseText}");
            }

            return $"{shell.Capture.CaptureStatusMessage}（加密媒体 {capturedMediaCount} 个）";
        });

        await StepAsync("N5 时间线按应用筛选", async () =>
        {
            shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Timeline;
            await WaitAsync(shell.Timeline.RefreshCommand.ExecuteAsync(null), TimeSpan.FromSeconds(30));
            var rider = shell.Timeline.AppFilterOptions.First(option => string.Equals(option.Value, "Rider", StringComparison.Ordinal));
            shell.Timeline.SelectedAppFilter = rider;
            await WaitUntilAsync(
                () => shell.Timeline.Events.Count > 0 &&
                      shell.Timeline.Events.All(item => string.Equals(item.AppName, "Rider", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(20),
                "应用筛选未生效");
            var filtered = shell.Timeline.Events.Count;
            shell.Timeline.SelectedAppFilter = AppFilterOption.All;
            await WaitUntilAsync(() => shell.Timeline.Events.Count >= filtered, TimeSpan.FromSeconds(20), "筛选未重置");
            return $"riderRows={filtered}";
        });

        await StepAsync("N5 时间线正文搜索", async () =>
        {
            shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Timeline;
            await WaitAsync(shell.Timeline.RefreshCommand.ExecuteAsync(null), TimeSpan.FromSeconds(30));
            var baseline = shell.Timeline.Events.Count;
            var box = FindTextBox(window, "搜索应用、标题或正文");
            // Typing must filter without an extra Refresh click; the box is a search field.
            new TextBoxAutomationPeer(box).SetValue("数据库迁移");
            await WaitUntilAsync(
                () => !shell.Timeline.IsLoading &&
                      shell.Timeline.Events.Count > 0 &&
                      shell.Timeline.Events.Count < baseline,
                TimeSpan.FromSeconds(30),
                $"时间线搜索未过滤：{shell.Timeline.Events.Count}/{baseline}");
            var filtered = shell.Timeline.Events.Count;
            if (!shell.Timeline.Events.Any(item =>
                    item.Title.Contains("数据库迁移", StringComparison.Ordinal) ||
                    (item.DetailText?.Contains("数据库迁移", StringComparison.Ordinal) ?? false)))
            {
                throw new InvalidOperationException("时间线搜索没有保留正文匹配项");
            }

            new TextBoxAutomationPeer(box).SetValue(string.Empty);
            await WaitUntilAsync(
                () => !shell.Timeline.IsLoading && shell.Timeline.Events.Count == baseline,
                TimeSpan.FromSeconds(30),
                "清空搜索后时间线未恢复");
            return $"{baseline}->{filtered}->{baseline}";
        });

        await StepAsync("N5 删除与撤销", async () =>
        {
            var target = shell.Timeline.Events.FirstOrDefault(item => item.Event.Id == "today-temp")
                         ?? throw new InvalidOperationException("删除测试事件缺失");
            shell.Timeline.SelectedEvent = target;
            await RunWithConfirmationAsync(
                () => shell.Timeline.DeleteSelectedEventCommand.ExecuteAsync(null),
                TimeSpan.FromSeconds(20),
                "删除确认对话框未出现");
            await WaitUntilAsync(
                () => shell.Timeline.Events.All(item => item.Event.Id != "today-temp"),
                TimeSpan.FromSeconds(20),
                "删除未生效");
            await WaitAsync(shell.Timeline.UndoDeleteCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            await WaitUntilAsync(
                () => shell.Timeline.Events.Any(item => item.Event.Id == "today-temp"),
                TimeSpan.FromSeconds(20),
                "撤销删除未恢复记录");
            return $"undo={shell.Timeline.UndoDeleteText}";
        });

        await StepAsync("N5 相邻合并与撤销", async () =>
        {
            var target = shell.Timeline.Events.FirstOrDefault(item => item.Event.Id == "today-rider-1")
                         ?? throw new InvalidOperationException("合并测试事件缺失");
            shell.Timeline.SelectedEvent = target;
            await WaitUntilAsync(
                () => shell.Timeline.MergeSelectedEventCommand.CanExecute(null),
                TimeSpan.FromSeconds(10),
                "相邻合并不可用");
            await RunWithConfirmationAsync(
                () => shell.Timeline.MergeSelectedEventCommand.ExecuteAsync(null),
                TimeSpan.FromSeconds(20),
                "合并确认对话框未出现");
            await WaitUntilAsync(
                () => shell.Timeline.Events.Any(item => item.IsMerged),
                TimeSpan.FromSeconds(20),
                "合并未生效");
            await WaitAsync(shell.Timeline.UndoMergeCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            await WaitUntilAsync(
                () => shell.Timeline.Events.All(item => !item.IsMerged),
                TimeSpan.FromSeconds(20),
                "撤销合并未恢复原始记录");
            return "merge/undo ok";
        });

        await StepAsync("N5 时间线来源筛选", async () =>
        {
            shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Timeline;
            var microphone = shell.Timeline.SourceFilterOptions.First(
                option => option.Value == SourceKind.MicrophoneAudio);
            shell.Timeline.SelectedSourceFilter = microphone;
            await WaitUntilAsync(
                () => shell.Timeline.Events.Count > 0 &&
                      shell.Timeline.Events.All(item => item.Event.Source == SourceKind.MicrophoneAudio),
                TimeSpan.FromSeconds(20),
                "来源筛选未生效");
            var filtered = shell.Timeline.Events.Count;

            shell.Timeline.SelectedSourceFilter = SourceFilterOption.All;
            await WaitUntilAsync(
                () => shell.Timeline.Events.Count > filtered,
                TimeSpan.FromSeconds(20),
                "来源筛选未重置");
            return $"microphoneRows={filtered}";
        });

        await StepAsync("N5 会议标记与取消", async () =>
        {
            shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Timeline;
            var target = shell.Timeline.Events.FirstOrDefault(item => item.Event.Id == "meeting-window-1")
                         ?? throw new InvalidOperationException("会议标记测试事件缺失");
            shell.Timeline.SelectedEvent = target;
            await WaitUntilAsync(
                () => shell.Timeline.CanToggleMeetingMarker,
                TimeSpan.FromSeconds(10),
                "会议标记按钮不可用");
            await WaitAsync(shell.Timeline.ToggleMeetingMarkerCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            await WaitUntilAsync(
                () => shell.Timeline.MeetingMarkerButtonText.Contains("取消", StringComparison.Ordinal),
                TimeSpan.FromSeconds(10),
                "会议标记未生效");
            await WaitAsync(shell.Timeline.ToggleMeetingMarkerCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            await WaitUntilAsync(
                () => shell.Timeline.MeetingMarkerButtonText.Contains("标记为会议", StringComparison.Ordinal),
                TimeSpan.FromSeconds(10),
                "取消会议标记未生效");
            return $"marker={shell.Timeline.MeetingMarkerButtonText}";
        });

        await StepAsync("N5 加载更早记录", async () =>
        {
            shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Timeline;
            // The seed keeps 220 rows on a historical day, more than one page, outside every
            // report window. Select it through the same date navigation the evidence link uses.
            var today = DateOnly.FromDateTime(DateTime.Now);
            var paginationDate = today.AddDays(-20);
            await shell.Timeline.NavigateToDateAsync(paginationDate);
            await WaitUntilAsync(
                () => shell.Timeline.SelectedDate?.Date == paginationDate && !shell.Timeline.IsLoading,
                TimeSpan.FromSeconds(20),
                "未能切换到分页测试日期");
            if (!shell.Timeline.HasMore)
            {
                throw new InvalidOperationException(
                    $"分页测试日期应超过一页：rows={shell.Timeline.Events.Count}");
            }

            var before = shell.Timeline.Events.Count;
            await ClickButtonAsync(window, "加载更早的活动记录");
            await WaitUntilAsync(
                () => shell.Timeline.Events.Count > before && !shell.Timeline.IsLoadingMore,
                TimeSpan.FromSeconds(20),
                "加载更早记录未追加");
            var after = shell.Timeline.Events.Count;

            await shell.Timeline.NavigateToDateAsync(today);
            await WaitUntilAsync(
                () => shell.Timeline.SelectedDate?.Date == today && !shell.Timeline.IsLoading,
                TimeSpan.FromSeconds(20),
                "未能返回今天的时间线");
            return $"{before}->{after}";
        });

        await StepAsync("N5 排除应用并恢复黑名单", async () =>
        {
            shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Timeline;
            var target = shell.Timeline.Events.FirstOrDefault(item => item.Event.Id == "today-word")
                         ?? throw new InvalidOperationException("排除测试事件缺失");
            shell.Timeline.SelectedEvent = target;
            var before = (shell.Capture.BlacklistText ?? string.Empty)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            if (before.Contains("WINWORD", StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("排除测试前置状态不正确：WINWORD 已在黑名单中");
            }

            await RunWithConfirmationAsync(
                () => ClickButtonAsync(window, "排除选中事件的应用"),
                TimeSpan.FromSeconds(20),
                "排除应用确认框未出现");
            await WaitUntilAsync(
                () => shell.Timeline.StatusMessage.Contains("已排除 WINWORD", StringComparison.Ordinal),
                TimeSpan.FromSeconds(10),
                $"排除应用未生效：{shell.Timeline.StatusMessage}");

            // Undo through the same blacklist field the settings page owns, so later steps start
            // from the original list and the excluded app is captured again.
            shell.Capture.BlacklistText = string.Join(Environment.NewLine, before);
            await WaitAsync(shell.Capture.SaveBlacklistCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            var after = (shell.Capture.BlacklistText ?? string.Empty)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (after.Contains("WINWORD", StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"黑名单未恢复：{shell.Capture.BlacklistStatusMessage}");
            }

            return $"excluded=WINWORD restored={before.Count}";
        });

        await StepAsync("N3 检索证据（真实 embedding）", async () =>
        {
            if (shell.Search is null)
            {
                throw new SkipStepException("检索页未装配");
            }

            shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Search;
            shell.Search.Query = "数据库迁移";
            await WaitAsync(shell.Search.SearchCommand.ExecuteAsync(null), TimeSpan.FromSeconds(120));
            if (shell.Search.Evidence.Count == 0)
            {
                throw new InvalidOperationException($"未命中证据：{shell.Search.StatusMessage}");
            }

            return $"evidence={shell.Search.Evidence.Count} status={shell.Search.StatusMessage}";
        });

        await StepAsync("N3 证据问答（真实模型）", async () =>
        {
            if (shell.Search is null)
            {
                throw new SkipStepException("检索页未装配");
            }

            shell.Search.Query = "今天完成了哪些数据库迁移工作";
            await WaitAsync(shell.Search.AskCommand.ExecuteAsync(null), TimeSpan.FromSeconds(240));
            if (!shell.Search.HasAnswer || string.IsNullOrWhiteSpace(shell.Search.Answer))
            {
                throw new InvalidOperationException($"未生成回答：{shell.Search.ErrorMessage}");
            }

            return $"meta={shell.Search.AnswerMeta} chars={shell.Search.Answer.Length}";
        });

        await StepAsync("N3 回答复制与折叠", async () =>
        {
            if (shell.Search is null || !shell.Search.HasAnswer)
            {
                throw new SkipStepException("没有可复制的回答");
            }

            if (!shell.Search.CopyAnswerCommand.CanExecute(null))
            {
                throw new InvalidOperationException("回答复制不可用");
            }

            await WaitAsync(shell.Search.CopyAnswerCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            if (!shell.Search.StatusMessage.Contains("已复制", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"回答复制失败：{shell.Search.StatusMessage}");
            }

            var before = shell.Search.IsAnswerExpanded;
            shell.Search.ToggleAnswerCommand.Execute(null);
            await WaitUntilAsync(
                () => shell.Search.IsAnswerExpanded != before,
                TimeSpan.FromSeconds(10),
                "回答折叠未切换");
            shell.Search.ToggleAnswerCommand.Execute(null);
            return $"status={shell.Search.StatusMessage}";
        });

        await StepAsync("N3 回答导出为 Markdown", async () =>
        {
            if (shell.Search is null || !shell.Search.HasAnswer)
            {
                throw new SkipStepException("没有可导出的回答");
            }

            var path = Path.Combine(directory, "e2e-answer.md");
            shell.Search.SaveFilePicker = new E2ESaveFilePicker(path);
            await WaitAsync(shell.Search.ExportAnswerCommand.ExecuteAsync(null), TimeSpan.FromSeconds(60));
            if (!File.Exists(path) || new FileInfo(path).Length == 0)
            {
                throw new InvalidOperationException($"问答导出缺失：{shell.Search.StatusMessage}");
            }

            return $"bytes={new FileInfo(path).Length} status={shell.Search.StatusMessage}";
        });

        await StepAsync("N3 空查询校验", async () =>
        {
            if (shell.Search is null)
            {
                throw new SkipStepException("检索页未装配");
            }

            shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Search;
            shell.Search.Query = "   ";
            await WaitAsync(shell.Search.SearchCommand.ExecuteAsync(null), TimeSpan.FromSeconds(10));
            if (!shell.Search.HasError || string.IsNullOrWhiteSpace(shell.Search.ErrorMessage))
            {
                throw new InvalidOperationException("空查询没有给出提示");
            }

            return shell.Search.ErrorMessage;
        });

        await StepAsync("N3 键盘输入检索并点击证据回链", async () =>
        {
            if (shell.Search is null)
            {
                throw new SkipStepException("检索页未装配");
            }

            await RaiseKeyAsync(window, Key.F, KeyModifiers.Control);
            var box = FindTextBox(window, "检索关键词或问题");
            // Accessibility SetValue is the same text path a screen reader or IME commit uses.
            new TextBoxAutomationPeer(box).SetValue("数据库迁移");
            await RaiseKeyAsync(box, Key.Enter);
            await WaitUntilAsync(
                () => shell.Search.Evidence.Count > 0 && !shell.Search.IsBusy,
                TimeSpan.FromSeconds(120),
                $"键盘检索未返回证据：{shell.Search.StatusMessage}");
            var expected = shell.Search.Evidence[0].Reference.EventId;
            await SettleAsync(window);
            await ClickButtonAsync(window, "定位到时间线对应记录");
            await WaitUntilAsync(
                () => shell.SelectedWorkspaceIndex == (int)WorkspaceKind.Timeline &&
                      string.Equals(shell.Timeline.SelectedEvent?.Event.Id, expected, StringComparison.Ordinal),
                TimeSpan.FromSeconds(20),
                "证据卡片未跳转到对应时间线记录");
            return $"evidence={shell.Search.Evidence.Count} jump={expected}";
        });

        await StepAsync("N6 日报生成、真实进度与导出", async () =>
        {
            shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Reports;
            shell.Reports.ShowDailyCommand.Execute(null);
            var progressSeen = false;
            void OnProgress(object? _, System.ComponentModel.PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(shell.Reports.ProgressPulse) && shell.Reports.ProgressPulse > 0)
                {
                    progressSeen = true;
                }
            }

            shell.Reports.PropertyChanged += OnProgress;
            try
            {
                await WaitAsync(shell.Reports.GenerateCommand.ExecuteAsync(null), TimeSpan.FromSeconds(300));
            }
            finally
            {
                shell.Reports.PropertyChanged -= OnProgress;
            }

            if (!shell.Reports.HasReport || string.IsNullOrWhiteSpace(shell.Reports.Markdown))
            {
                throw new InvalidOperationException($"日报未生成：{shell.Reports.StatusMessage}");
            }

            if (!progressSeen)
            {
                throw new InvalidOperationException("日报生成期间没有观察到真实进度");
            }

            shell.Reports.SaveFilePicker = new E2ESaveFilePicker(Path.Combine(directory, "daily-export.md"));
            await WaitAsync(shell.Reports.ExportCommand.ExecuteAsync(null), TimeSpan.FromSeconds(30));
            if (!shell.Reports.StatusMessage.Contains("已导出", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"日报导出未完成：{shell.Reports.StatusMessage}");
            }

            return $"versions={shell.Reports.Versions.Count} status={shell.Reports.StatusMessage}";
        });

        await StepAsync("N6 日报审阅与版本对比", async () =>
        {
            shell.Reports.ShowDailyCommand.Execute(null);
            if (!shell.Reports.HasReport)
            {
                throw new InvalidOperationException("日报审阅缺少报告");
            }

            shell.Reports.ReviewNote = "E2E 已核对来源";
            await WaitAsync(shell.Reports.SaveReviewNoteCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            await WaitAsync(shell.Reports.ConfirmReportCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            if (!shell.Reports.IsConfirmed)
            {
                throw new InvalidOperationException($"日报未确认：{shell.Reports.ReviewStatusMessage}");
            }

            await WaitAsync(shell.Reports.RegenerateCommand.ExecuteAsync(null), TimeSpan.FromSeconds(300));
            await WaitUntilAsync(
                () => shell.Reports.Versions.Count >= 2,
                TimeSpan.FromSeconds(20),
                "强制重生成没有产生第二个版本");
            shell.Reports.ToggleDiffCommand.Execute(null);
            await WaitUntilAsync(
                () => shell.Reports.IsDiffVisible && shell.Reports.DiffLines.Count > 0,
                TimeSpan.FromSeconds(20),
                "版本对比没有生成差异行");
            var diffLines = shell.Reports.DiffLines.Count;
            shell.Reports.ToggleDiffCommand.Execute(null);

            await WaitAsync(shell.Reports.ReopenReportCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            if (shell.Reports.IsConfirmed)
            {
                throw new InvalidOperationException("退回草稿未生效");
            }

            return $"versions={shell.Reports.Versions.Count} diffLines={diffLines} state={shell.Reports.ReviewStateText}";
        });

        await StepAsync("N6 客户视图导出脱敏", async () =>
        {
            shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Reports;
            shell.Reports.ShowDailyCommand.Execute(null);
            var original = shell.Reports.SelectedAudience;
            shell.Reports.SelectedAudience = shell.Reports.AudienceOptions.First(
                option => option.Kind == ReportAudience.ClientProgress);
            if (!shell.Reports.IsClientProgressAudience)
            {
                throw new InvalidOperationException("输出对象未切换到客户进展");
            }

            var path = Path.Combine(directory, "daily-client-view.json");
            shell.Reports.SaveFilePicker = new E2ESaveFilePicker(path);
            await WaitAsync(shell.Reports.ExportCommand.ExecuteAsync(null), TimeSpan.FromSeconds(60));
            if (!File.Exists(path) || new FileInfo(path).Length == 0)
            {
                throw new InvalidOperationException($"客户视图导出缺失：{shell.Reports.StatusMessage}");
            }

            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            foreach (var forbidden in ClientViewForbiddenKeys)
            {
                if (document.RootElement.TryGetProperty(forbidden, out _))
                {
                    throw new InvalidOperationException($"客户视图仍包含敏感字段：{forbidden}");
                }
            }

            shell.Reports.SelectedAudience = original;
            return $"bytes={new FileInfo(path).Length} sensitiveKeys=removed";
        });

        await StepAsync("N6 报告结论证据回链", async () =>
        {
            shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Reports;
            shell.Reports.ShowDailyCommand.Execute(null);
            var claim = shell.Reports.ReportClaims.FirstOrDefault(item => item.Evidence.Count > 0)
                        ?? throw new SkipStepException("日报没有可回链的已引用结论");
            var expected = claim.Evidence[0].EventId;
            await SettleAsync(window);
            await ClickButtonAsync(window, "查看证据对应时间线");
            await WaitUntilAsync(
                () => shell.SelectedWorkspaceIndex == (int)WorkspaceKind.Timeline &&
                      string.Equals(shell.Timeline.SelectedEvent?.Event.Id, expected, StringComparison.Ordinal),
                TimeSpan.FromSeconds(20),
                "日报结论证据未跳转到时间线");
            return $"claim={claim.SectionLabel} evidence={expected}";
        });

        await StepAsync("N6 日报多格式导出", async () =>
        {
            foreach (var extension in ReportExportExtensions)
            {
                var path = Path.Combine(directory, $"daily-export.{extension}");
                shell.Reports.SaveFilePicker = new E2ESaveFilePicker(path);
                await WaitAsync(shell.Reports.ExportCommand.ExecuteAsync(null), TimeSpan.FromSeconds(60));
                if (!File.Exists(path) || new FileInfo(path).Length == 0)
                {
                    throw new InvalidOperationException($"日报 {extension} 导出缺失：{shell.Reports.StatusMessage}");
                }
            }

            return "svg/png/pdf/json";
        });

        await StepAsync("N7 周报洞察与分类", async () =>
        {
            // The report claim evidence step above navigated away; the weekly view must be on
            // screen for its insight cards to be realized and measurable.
            shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Reports;
            shell.Reports.ShowWeeklyCommand.Execute(null);
            await WaitAsync(shell.Reports.WeeklyReportCommand.ExecuteAsync(null), TimeSpan.FromSeconds(300));
            if (!shell.Reports.HasWeeklyReport || string.IsNullOrWhiteSpace(shell.Reports.WeeklyMarkdown))
            {
                throw new InvalidOperationException($"周报未生成：{shell.Reports.WeeklyStatus}");
            }

            if (!shell.Reports.HasWeeklyInsights || shell.Reports.WeeklyInsights.Count < 3)
            {
                throw new InvalidOperationException($"周度洞察不足：{shell.Reports.WeeklyInsights.Count}");
            }

            if (!shell.Reports.WeeklyMarkdown.Contains("## 周度洞察", StringComparison.Ordinal) ||
                !shell.Reports.WeeklyMarkdown.Contains("## 应用分类", StringComparison.Ordinal) ||
                !shell.Reports.WeeklyMarkdown.Contains("开发", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("周报缺少洞察/分类章节");
            }

            // Insight details are long Chinese sentences beside an action button: they must wrap
            // inside the card instead of sliding under the button (seen in a real-render review).
            // The items were just added; let layout materialize them before measuring.
            await SettleAsync(window);
            var insights = shell.Reports.WeeklyInsights.Select(item => item.Detail).ToHashSet(StringComparer.Ordinal);
            var insightBlocks = window.GetVisualDescendants().OfType<TextBlock>()
                .Where(block => block.Text is { } text && insights.Contains(text))
                .ToArray();
            if (insightBlocks.Length == 0)
            {
                throw new InvalidOperationException("周度洞察正文没有渲染");
            }

            foreach (var block in insightBlocks)
            {
                var card = block.GetVisualAncestors().OfType<Border>().FirstOrDefault();
                if (card is null || !card.GetVisualDescendants().OfType<Button>().Any())
                {
                    throw new InvalidOperationException("周度洞察卡片缺少按钮");
                }

                var textRight = block.TranslatePoint(new Point(block.Bounds.Width, 0), window)!.Value.X;
                var cardRight = card.TranslatePoint(new Point(card.Bounds.Width, 0), window)!.Value.X;
                if (textRight > cardRight + 0.5 || block.DesiredSize.Width > block.Bounds.Width + 1)
                {
                    throw new InvalidOperationException(
                        $"周度洞察正文被裁剪：need={block.DesiredSize.Width:0} bounds={block.Bounds.Width:0} textRight={textRight:0} cardRight={cardRight:0} text={block.Text}");
                }
            }

            var weeklyPath = Path.Combine(directory, "weekly-export.md");
            shell.Reports.SaveFilePicker = new E2ESaveFilePicker(weeklyPath);
            await WaitAsync(shell.Reports.ExportWeeklyCommand.ExecuteAsync(null), TimeSpan.FromSeconds(60));
            if (!File.Exists(weeklyPath) || new FileInfo(weeklyPath).Length == 0)
            {
                throw new InvalidOperationException($"周报导出缺失：{shell.Reports.ErrorMessage}");
            }

            return $"insights={shell.Reports.WeeklyInsights.Count} categories=开发 export={new FileInfo(weeklyPath).Length}B status={shell.Reports.WeeklyStatus}";
        });

        await StepAsync("N7 周度洞察回链", async () =>
        {
            shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Reports;
            shell.Reports.ShowWeeklyCommand.Execute(null);
            await WaitUntilAsync(
                () => shell.Reports.WeeklyInsights.Count > 0,
                TimeSpan.FromSeconds(20),
                "周报没有可回链的洞察");
            var insight = shell.Reports.WeeklyInsights[0];
            await SettleAsync(window);
            await ClickButtonAsync(window, "查看洞察对应时间线");
            await WaitUntilAsync(
                () => shell.SelectedWorkspaceIndex == (int)WorkspaceKind.Timeline,
                TimeSpan.FromSeconds(20),
                "周度洞察未跳转到时间线");
            return $"insight={insight.Title}";
        });

        await StepAsync("N8 区间报告、模板与 Markdown 复制", async () =>
        {
            shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Reports;
            shell.Reports.ShowRangeCommand.Execute(null);
            var today = DateTimeOffset.Now.Date;
            shell.Reports.RangeFromDate = today.AddDays(-6);
            shell.Reports.RangeToDate = today;
            await WaitAsync(shell.Reports.RangeGenerateCommand.ExecuteAsync(null), TimeSpan.FromSeconds(300));
            if (!shell.Reports.HasRangeReport || string.IsNullOrWhiteSpace(shell.Reports.RangeMarkdown))
            {
                throw new InvalidOperationException($"区间报告未生成：{shell.Reports.RangeStatus}");
            }

            if (shell.Reports.RangeVersions.Count == 0)
            {
                throw new InvalidOperationException("区间版本列表为空");
            }

            shell.Reports.SelectedTemplate = shell.Reports.TemplateOptions.First(option => option.Kind == AiAssistant.Application.Ports.ReportTemplateKind.Standup);
            shell.Reports.IncludeTimeline = false;
            if (!shell.Reports.IsStandupTemplate)
            {
                throw new InvalidOperationException("模板切换未生效");
            }

            await WaitAsync(shell.Reports.CopyMarkdownCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            if (!shell.Reports.CopyStatusMessage.Contains("已复制", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Markdown 未复制：{shell.Reports.CopyStatusMessage}");
            }

            // Quick-range buttons recompute the picker bounds without touching the generated report.
            shell.Reports.RangeLast7DaysCommand.Execute(null);
            var last7 = (shell.Reports.RangeToDate!.Value - shell.Reports.RangeFromDate!.Value).Days;
            shell.Reports.RangeLast30DaysCommand.Execute(null);
            var last30 = (shell.Reports.RangeToDate!.Value - shell.Reports.RangeFromDate!.Value).Days;
            if (last7 != 6 || last30 != 29)
            {
                throw new InvalidOperationException($"快捷区间不正确：7天={last7 + 1}，30天={last30 + 1}");
            }

            var rangePath = Path.Combine(directory, "range-export.md");
            shell.Reports.SaveFilePicker = new E2ESaveFilePicker(rangePath);
            await WaitAsync(shell.Reports.RangeExportCommand.ExecuteAsync(null), TimeSpan.FromSeconds(60));
            if (!File.Exists(rangePath) || new FileInfo(rangePath).Length == 0)
            {
                throw new InvalidOperationException($"区间报告导出缺失：{shell.Reports.ErrorMessage}");
            }

            shell.Reports.SelectedTemplate = shell.Reports.TemplateOptions.First(option => option.Kind == AiAssistant.Application.Ports.ReportTemplateKind.Daily);
            shell.Reports.IncludeTimeline = true;
            return $"range={shell.Reports.RangeVersions.Count} copy={shell.Reports.CopyStatusMessage} export={new FileInfo(rangePath).Length}B";
        });

        await StepAsync("N9 会议列表与摘要", async () =>
        {
            if (shell.Meetings is null)
            {
                throw new InvalidOperationException("会议页未装配");
            }

            shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Meetings;
            await WaitAsync(shell.Meetings.RefreshCommand.ExecuteAsync(null), TimeSpan.FromSeconds(30));
            await WaitUntilAsync(() => shell.Meetings.Meetings.Count > 0, TimeSpan.FromSeconds(20), "会议片段为空");
            var meeting = shell.Meetings.Meetings.FirstOrDefault(item => item.Slice.Apps.Contains("Zoom", StringComparer.OrdinalIgnoreCase))
                          ?? shell.Meetings.Meetings[0];
            shell.Meetings.SelectedMeeting = meeting;
            await WaitAsync(shell.Meetings.GenerateSummaryCommand.ExecuteAsync(null), TimeSpan.FromSeconds(240));
            if (!shell.Meetings.HasSummary || shell.Meetings.SummaryPoints.Count is < 3 or > 5)
            {
                throw new InvalidOperationException($"会议摘要不完整：{shell.Meetings.SummaryStatus}");
            }

            if (shell.Meetings.SummaryPoints.Any(item => item.Text.Contains("[]", StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("摘要文本残留空的引用括号");
            }

            return $"meeting={meeting.Title} points={shell.Meetings.SummaryPoints.Count} transcripts={meeting.Transcripts.Count}";
        });

        await StepAsync("N9 摘要证据回链", async () =>
        {
            if (shell.Meetings is null)
            {
                throw new InvalidOperationException("会议页未装配");
            }

            var point = shell.Meetings.SummaryPoints.FirstOrDefault(item => item.Evidence.Count > 0)
                        ?? throw new InvalidOperationException("摘要没有证据链接");
            var evidence = point.Evidence[0];
            var targetId = evidence.Evidence.EventId;
            evidence.OpenCommand.Execute(null);
            await WaitUntilAsync(
                () => shell.SelectedWorkspaceIndex == (int)WorkspaceKind.Timeline &&
                      string.Equals(shell.Timeline.SelectedEvent?.Event.Id, targetId, StringComparison.Ordinal),
                TimeSpan.FromSeconds(20),
                "证据未跳转到时间线");
            return $"evidence={targetId}";
        });

        await StepAsync("N9 转录证据回链", async () =>
        {
            if (shell.Meetings is null)
            {
                throw new InvalidOperationException("会议页未装配");
            }

            shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Meetings;
            await WaitAsync(shell.Meetings.RefreshCommand.ExecuteAsync(null), TimeSpan.FromSeconds(30));
            var meeting = shell.Meetings.Meetings.FirstOrDefault(item => item.Transcripts.Count > 0)
                          ?? throw new InvalidOperationException("没有带转录的会议片段");
            shell.Meetings.SelectedMeeting = meeting;
            var transcript = meeting.Transcripts[0];
            var expected = transcript.Evidence.EventId;
            await SettleAsync(window);
            await ClickButtonAsync(window, "查看转录对应时间线");
            await WaitUntilAsync(
                () => shell.SelectedWorkspaceIndex == (int)WorkspaceKind.Timeline &&
                      string.Equals(shell.Timeline.SelectedEvent?.Event.Id, expected, StringComparison.Ordinal),
                TimeSpan.FromSeconds(20),
                "转录证据未跳转到时间线");
            return $"transcript={expected}";
        });

        await StepAsync("N9 会议空态", async () =>
        {
            if (shell.Meetings is null)
            {
                throw new InvalidOperationException("会议页未装配");
            }

            shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Meetings;
            shell.Meetings.SelectedDate = DateTimeOffset.Now.AddDays(-1);
            await WaitAsync(shell.Meetings.RefreshCommand.ExecuteAsync(null), TimeSpan.FromSeconds(30));
            if (shell.Meetings.HasMeetings)
            {
                throw new InvalidOperationException("昨天不应有会议片段");
            }

            if (!shell.Meetings.StatusMessage.Contains("没有", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"会议空态说明缺失：{shell.Meetings.StatusMessage}");
            }

            shell.Meetings.SelectedDate = DateTimeOffset.Now;
            await WaitAsync(shell.Meetings.RefreshCommand.ExecuteAsync(null), TimeSpan.FromSeconds(30));
            if (!shell.Meetings.HasMeetings)
            {
                throw new InvalidOperationException("返回今天后会议片段未恢复");
            }

            return "empty=ok restored";
        });

        await StepAsync("N10 诊断资源占用与设置深链", async () =>
        {
            shell.ShowDiagnostics();
            await WaitAsync(shell.Diagnostics.RefreshCommand.ExecuteAsync(null), TimeSpan.FromSeconds(30));
            await WaitUntilAsync(() => shell.Diagnostics.HasRuntimeResource, TimeSpan.FromSeconds(15), "资源采样未出现");
            if (!shell.Diagnostics.RuntimeResourceText.Contains("CPU", StringComparison.Ordinal) ||
                !shell.Diagnostics.RuntimeResourceText.Contains("磁盘剩余", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"资源文本不完整：{shell.Diagnostics.RuntimeResourceText}");
            }

            shell.ShowSettings(SettingsCategory.Model);
            shell.ShowSettings(SettingsCategory.Capture);
            await WaitUntilAsync(
                () => shell.SettingsWindow?.SelectedCategory?.Key == SettingsCategory.Capture,
                TimeSpan.FromSeconds(10),
                "设置深链未跳到采集");

            var diagnosticsOpened = false;
            shell.DiagnosticsRequested += () => diagnosticsOpened = true;
            shell.ShowDiagnostics();
            await WaitUntilAsync(() => diagnosticsOpened, TimeSpan.FromSeconds(10), "诊断深链未打开窗口");

            shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Meetings;
            await WaitUntilAsync(
                () => shell.SelectedWorkspaceIndex == (int)WorkspaceKind.Meetings,
                TimeSpan.FromSeconds(10),
                "会议工作区未切换");

            shell.ShowSettings(SettingsCategory.Model);
            return $"resources={shell.Diagnostics.RuntimeResourceText}";
        });

        await StepAsync("设置：创建项目与规则并删除", async () =>
        {
            shell.ShowSettings(SettingsCategory.Projects);
            var projects = shell.Settings.Projects;
            projects.NewProjectName = "E2E 项目";
            projects.NewProjectDescription = "端到端规则验证";
            await WaitAsync(projects.AddProjectCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            await WaitUntilAsync(
                () => projects.Projects.Any(item => string.Equals(item.Name, "E2E 项目", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(10),
                "项目未创建");
            var created = projects.Projects.First(item => string.Equals(item.Name, "E2E 项目", StringComparison.Ordinal));
            projects.SelectedProject = created;
            projects.RuleField = projects.FieldOptions.First(option => option.Kind == ProjectRuleField.AppName);
            projects.RuleMatch = projects.MatchOptions.First(option => option.Kind == ProjectRuleMatch.Contains);
            projects.RulePattern = "Rider";
            await WaitAsync(projects.AddRuleCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            await WaitUntilAsync(
                () => projects.Rules.Any(item => string.Equals(item.Pattern, "Rider", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(10),
                "项目规则未创建");

            // The timeline assignment dropdown owns a separate view model: a project created here
            // must appear there without restarting the app.
            await WaitUntilAsync(
                () => shell.Timeline.ProjectOptions.Any(item =>
                    string.Equals(item.Name, "E2E 项目", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(10),
                "新建项目没有出现在时间线归属下拉框");

            shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Timeline;
            var assignTarget = shell.Timeline.Events.FirstOrDefault(item => item.Event.Id == "today-rider-1")
                               ?? throw new InvalidOperationException("项目归属测试事件缺失");
            shell.Timeline.SelectedEvent = assignTarget;
            await WaitUntilAsync(
                () => shell.Timeline.SelectedEvent?.Event.Id == "today-rider-1",
                TimeSpan.FromSeconds(10),
                "时间线未选中项目归属测试事件");
            // Selecting an event kicks off an async attribution read; let it settle before
            // choosing a project so its result cannot overwrite the user's selection.
            await Task.Delay(500);
            shell.Timeline.SelectedProject = shell.Timeline.ProjectOptions.First(item =>
                string.Equals(item.Name, "E2E 项目", StringComparison.Ordinal));
            await WaitUntilAsync(
                () => shell.Timeline.AssignProjectCommand.CanExecute(null),
                TimeSpan.FromSeconds(10),
                "保存归属不可用");
            await WaitAsync(shell.Timeline.AssignProjectCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            await WaitUntilAsync(
                () => shell.Timeline.ProjectCorrectionStatus.Contains("E2E 项目", StringComparison.Ordinal),
                TimeSpan.FromSeconds(10),
                "项目归属未生效");
            await WaitAsync(shell.Timeline.ClearProjectCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            await WaitUntilAsync(
                () => shell.Timeline.ProjectCorrectionStatus.Contains("未归属", StringComparison.Ordinal),
                TimeSpan.FromSeconds(10),
                "清除项目归属未生效");

            shell.ShowSettings(SettingsCategory.Projects);
            await WaitAsync(projects.DeleteProjectCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            await WaitUntilAsync(
                () => projects.Projects.All(item => !string.Equals(item.Name, "E2E 项目", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(10),
                "项目未删除");
            await WaitUntilAsync(
                () => shell.Timeline.ProjectOptions.All(item =>
                    !string.Equals(item.Name, "E2E 项目", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(10),
                "删除项目后时间线仍显示该归属");
            return $"created={created.Name} rule=Rider assign=ok deleted";
        });

        await StepAsync("设置：自动报告计划与应用分类覆盖", async () =>
        {
            shell.ShowSettings(SettingsCategory.Reports);
            var reports = shell.Reports;
            reports.ScheduleEnabled = true;
            reports.ScheduleTime = new TimeSpan(9, 30, 0);
            await WaitAsync(reports.SaveScheduleCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            if (!reports.ScheduleStatusMessage.Contains("已保存", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"自动日报设置未保存：{reports.ScheduleStatusMessage}");
            }

            reports.WeeklyScheduleEnabled = true;
            reports.WeeklyScheduleDay = reports.WeekdayOptions.First(option => option.Day == DayOfWeek.Sunday);
            reports.WeeklyScheduleTime = new TimeSpan(18, 0, 0);
            await WaitAsync(reports.SaveWeeklyScheduleCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            if (!reports.WeeklyScheduleStatus.Contains("已保存", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"自动周报设置未保存：{reports.WeeklyScheduleStatus}");
            }

            shell.ShowSettings(SettingsCategory.Projects);
            var projects = shell.Settings.Projects;
            projects.CategoryOverridesText = "Rider=开发\nSlack=沟通";
            await WaitAsync(projects.SaveCategoryOverridesCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            if (!projects.CategoryOverridesStatusMessage.Contains("已保存 2 条", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"分类覆盖未保存：{projects.CategoryOverridesStatusMessage}");
            }

            // Restore the isolated profile to defaults so later steps are unaffected.
            projects.CategoryOverridesText = string.Empty;
            await WaitAsync(projects.SaveCategoryOverridesCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            reports.ScheduleEnabled = false;
            await WaitAsync(reports.SaveScheduleCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            reports.WeeklyScheduleEnabled = false;
            await WaitAsync(reports.SaveWeeklyScheduleCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            return $"daily={reports.ScheduleStatusMessage} weekly={reports.WeeklyScheduleStatus} overrides=2->0";
        });

        await StepAsync("设置：导入并同步本地日历", async () =>
        {
            shell.ShowSettings(SettingsCategory.Calendar);
            var calendar = shell.Settings.Calendar;
            var icsPath = Path.Combine(directory, "e2e-calendar.ics");
            var start = DateTimeOffset.Now.Date.AddHours(9);
            var end = start.AddHours(1);
            await File.WriteAllTextAsync(
                icsPath,
                string.Join(
                    "\r\n",
                    [
                        "BEGIN:VCALENDAR",
                        "VERSION:2.0",
                        "PRODID:-//AiAssistant E2E//CN",
                        "BEGIN:VEVENT",
                        "UID:e2e-calendar-1",
                        $"DTSTAMP:{DateTimeOffset.UtcNow:yyyyMMddTHHmmssZ}",
                        $"DTSTART:{start.ToUniversalTime():yyyyMMddTHHmmssZ}",
                        $"DTEND:{end.ToUniversalTime():yyyyMMddTHHmmssZ}",
                        "SUMMARY:E2E 日历同步",
                        "END:VEVENT",
                        "END:VCALENDAR",
                        string.Empty
                    ]),
                CancellationToken.None);
            calendar.SelectedSource = CalendarSettingsViewModel.SourceOptions.First(
                option => option.Kind == CalendarSourceKind.IcsFile);
            calendar.IcsPath = icsPath;
            await WaitAsync(calendar.SaveCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            if (calendar.StatusMessage.Contains("失败", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"日历保存失败：{calendar.StatusMessage}");
            }

            await WaitAsync(calendar.SyncCommand.ExecuteAsync(null), TimeSpan.FromSeconds(60));
            if (calendar.StatusMessage.Contains("失败", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"日历同步失败：{calendar.StatusMessage}");
            }

            var synced = calendar.SyncStatusText;
            calendar.SelectedSource = CalendarSettingsViewModel.SourceOptions.First(option => option.Kind is null);
            await WaitAsync(calendar.SaveCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            if (!calendar.StatusMessage.Contains("已关闭", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"关闭日历未生效：{calendar.StatusMessage}");
            }

            return $"sync={synced} close=ok";
        });

        await StepAsync("设置：搜索跳转与 MCP 令牌轮换", async () =>
        {
            shell.ShowSettings(SettingsCategory.General);
            var settings = shell.SettingsWindow;
            settings.SearchText = "MCP";
            await WaitUntilAsync(
                () => settings.SearchResults.Any(result => result.Category == SettingsCategory.Mcp),
                TimeSpan.FromSeconds(10),
                "设置搜索没有命中 MCP");
            var hit = settings.SearchResults.First(result => result.Category == SettingsCategory.Mcp);
            settings.SelectedSearchResult = hit;
            await WaitUntilAsync(
                () => settings.SelectedCategory?.Key == SettingsCategory.Mcp && !settings.IsSearching,
                TimeSpan.FromSeconds(10),
                "设置搜索未跳转到 MCP");

            await WaitAsync(shell.Settings.RevealMcpTokenCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            var token = shell.Settings.McpTokenText;
            if (string.IsNullOrWhiteSpace(token) || token.Contains("点击", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("MCP 令牌未显示");
            }

            await WaitAsync(shell.Settings.RotateMcpTokenCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            if (string.Equals(token, shell.Settings.McpTokenText, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("MCP 令牌轮换未生效");
            }

            return $"search={hit.Title} tokenRotated";
        });

        await StepAsync("设置：主题分段按钮", async () =>
        {
            shell.ShowSettings(SettingsCategory.General);
            SettingsWindow? settings = null;
            await WaitUntilAsync(
                () => (settings = FindOpenWindow<SettingsWindow>()) is not null,
                TimeSpan.FromSeconds(10),
                "设置窗口未打开");
            var original = shell.ThemeVariant;

            await ClickButtonAsync(settings!, "主题深色");
            await WaitUntilAsync(
                () => shell.ThemeVariant == ThemeVariant.Dark,
                TimeSpan.FromSeconds(10),
                "深色分段未生效");
            await ClickButtonAsync(settings!, "主题浅色");
            await WaitUntilAsync(
                () => shell.ThemeVariant == ThemeVariant.Light,
                TimeSpan.FromSeconds(10),
                "浅色分段未生效");

            var restore = original == ThemeVariant.Dark
                ? "主题深色"
                : original == ThemeVariant.Light ? "主题浅色" : "主题跟随系统";
            await ClickButtonAsync(settings!, restore);
            await WaitUntilAsync(
                () => Equals(shell.ThemeVariant, original),
                TimeSpan.FromSeconds(10),
                $"主题未恢复到 {original}");
            return $"light/dark/restore={restore}";
        });

        await StepAsync("设置：敏感截图开关", async () =>
        {
            shell.ShowSettings(SettingsCategory.Privacy);
            SettingsWindow? settings = null;
            await WaitUntilAsync(
                () => (settings = FindOpenWindow<SettingsWindow>()) is not null,
                TimeSpan.FromSeconds(10),
                "设置窗口未打开");
            var before = shell.Capture.SensitiveScreenshotMaskingEnabled;
            await ClickButtonAsync(settings!, "自动隐藏敏感截图");
            await WaitUntilAsync(
                () => shell.Capture.SensitiveScreenshotMaskingEnabled != before,
                TimeSpan.FromSeconds(15),
                "敏感截图开关未切换");
            await ClickButtonAsync(settings!, "自动隐藏敏感截图");
            await WaitUntilAsync(
                () => shell.Capture.SensitiveScreenshotMaskingEnabled == before,
                TimeSpan.FromSeconds(15),
                "敏感截图开关未恢复");
            return $"masking={before}->toggled->{before}";
        });

        await StepAsync("设置：隐私证据通道开关", async () =>
        {
            shell.ShowSettings(SettingsCategory.Privacy);
            SettingsWindow? settings = null;
            await WaitUntilAsync(
                () => (settings = FindOpenWindow<SettingsWindow>()) is not null,
                TimeSpan.FromSeconds(10),
                "设置窗口未打开");
            var channels = shell.Capture.Channels;
            if (!channels.IsAvailable)
            {
                throw new SkipStepException("证据通道开关未装配");
            }

            var browserBefore = channels.BrowserTabIngestEnabled;
            await ClickButtonAsync(settings!, "浏览器标签页上报");
            await WaitUntilAsync(
                () => channels.BrowserTabIngestEnabled != browserBefore,
                TimeSpan.FromSeconds(15),
                $"浏览器标签页上报未切换：{channels.BrowserTabIngestDetail}");
            await ClickButtonAsync(settings!, "浏览器标签页上报");
            await WaitUntilAsync(
                () => channels.BrowserTabIngestEnabled == browserBefore,
                TimeSpan.FromSeconds(15),
                "浏览器标签页上报未恢复");

            var meetingBefore = channels.MeetingTranscriptionEnabled;
            await ClickButtonAsync(settings!, "会议转录");
            await WaitUntilAsync(
                () => channels.MeetingTranscriptionEnabled != meetingBefore ||
                      channels.MeetingTranscriptionDetail.Contains("失败", StringComparison.Ordinal) ||
                      channels.MeetingTranscriptionDetail.Contains("不可用", StringComparison.Ordinal),
                TimeSpan.FromSeconds(30),
                "会议转录开关既未生效也未说明原因");
            if (channels.MeetingTranscriptionEnabled != meetingBefore)
            {
                await ClickButtonAsync(settings!, "会议转录");
                await WaitUntilAsync(
                    () => channels.MeetingTranscriptionEnabled == meetingBefore,
                    TimeSpan.FromSeconds(30),
                    "会议转录未恢复");
            }

            return $"browser={browserBefore}->disabled->{browserBefore} meeting={meetingBefore}";
        });

        await StepAsync("设置：采集节奏保存", async () =>
        {
            shell.ShowSettings(SettingsCategory.Capture);
            var idleBefore = shell.Capture.CaptureIdleSeconds;
            var frameBefore = shell.Capture.CaptureMaxFrameSeconds;
            var restartRequested = false;
            void OnRestart(object? sender, EventArgs args) => restartRequested = true;
            shell.Capture.RestartRequested += OnRestart;
            try
            {
                shell.Capture.CaptureIdleSeconds = idleBefore + 5;
                await WaitAsync(shell.Capture.SaveCaptureSettingsCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
                if (!shell.Capture.CaptureSettingsStatusMessage.Contains("已保存", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"采集节奏保存失败：{shell.Capture.CaptureSettingsStatusMessage}");
                }

                if (restartRequested)
                {
                    throw new InvalidOperationException("仅修改采集节奏不应触发重启");
                }

                shell.Capture.CaptureIdleSeconds = idleBefore;
                await WaitAsync(shell.Capture.SaveCaptureSettingsCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            }
            finally
            {
                shell.Capture.RestartRequested -= OnRestart;
            }

            if (shell.Capture.CaptureIdleSeconds != idleBefore ||
                shell.Capture.CaptureMaxFrameSeconds != frameBefore)
            {
                throw new InvalidOperationException("采集节奏未恢复");
            }

            return $"idle={idleBefore}->{idleBefore + 5}->{idleBefore} frame={frameBefore}";
        });

        await StepAsync("设置：本地 MCP 启停与只读工具调用", async () =>
        {
            shell.ShowSettings(SettingsCategory.Mcp);
            var settings = shell.Settings;
            if (!settings.HasMcpControl)
            {
                throw new SkipStepException("本地 MCP 未装配");
            }

            if (!settings.McpEnabled)
            {
                await WaitAsync(settings.ToggleMcpEnabledCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            }

            if (!settings.McpEnabled)
            {
                throw new InvalidOperationException(
                    $"本地 MCP 未启用：{settings.McpStatusText} {settings.ErrorMessage}");
            }

            await WaitUntilAsync(
                () => settings.McpStatusText.Contains("运行中", StringComparison.Ordinal),
                TimeSpan.FromSeconds(20),
                $"本地 MCP 未监听：{settings.McpStatusText}");
            await WaitAsync(settings.RevealMcpTokenCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            var token = settings.McpTokenText;
            if (string.IsNullOrWhiteSpace(token) || token.Contains("点击", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("MCP 令牌未显示");
            }

            var endpoint = settings.McpStatusText
                .Split('·', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault(part => part.StartsWith("http://", StringComparison.Ordinal))
                ?? throw new InvalidOperationException($"无法从状态文本解析 MCP 端点：{settings.McpStatusText}");

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            async Task<JsonDocument> CallAsync(string body)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", "2025-03-26");
                using var response = await http.SendAsync(request);
                if (!response.IsSuccessStatusCode)
                {
                    throw new InvalidOperationException($"MCP HTTP {(int)response.StatusCode}");
                }

                return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            }

            using var list = await CallAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
            var tools = list.RootElement.GetProperty("result").GetProperty("tools");
            if (tools.GetArrayLength() < 6)
            {
                throw new InvalidOperationException($"只读工具数量不足：{tools.GetArrayLength()}");
            }

            using var call = await CallAsync(
                """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"activity_stats","arguments":{}}}""");
            var isError = call.RootElement.GetProperty("result").GetProperty("isError").GetBoolean();
            if (isError)
            {
                throw new InvalidOperationException("activity_stats 工具返回错误");
            }

            // Security: unauthenticated and cross-origin callers are rejected before any tool runs.
            using (var unauthorized = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(
                    """{"jsonrpc":"2.0","id":9,"method":"ping"}""",
                    Encoding.UTF8,
                    "application/json")
            })
            {
                using var response = await http.SendAsync(unauthorized);
                if (response.StatusCode != HttpStatusCode.Unauthorized)
                {
                    throw new InvalidOperationException($"未授权请求未被拒绝：{(int)response.StatusCode}");
                }
            }

            using (var crossOrigin = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(
                    """{"jsonrpc":"2.0","id":10,"method":"ping"}""",
                    Encoding.UTF8,
                    "application/json")
            })
            {
                crossOrigin.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                crossOrigin.Headers.TryAddWithoutValidation("Origin", "https://evil.example");
                using var response = await http.SendAsync(crossOrigin);
                if (response.StatusCode != HttpStatusCode.Forbidden)
                {
                    throw new InvalidOperationException($"跨源请求未被拒绝：{(int)response.StatusCode}");
                }
            }

            // Browser-tab ingest is the only write route. It must strip query/fragment and land as
            // a BrowserTab event the timeline can show.
            var ingestEndpoint = endpoint.Replace("/mcp", "/ingest/browser-tab", StringComparison.Ordinal);
            using (var ingest = new HttpRequestMessage(HttpMethod.Post, ingestEndpoint)
            {
                Content = new StringContent(
                    """{"url":"https://example.com/docs/page?token=secret#frag","title":"E2E 标签页","browser":"chrome","incognito":false}""",
                    Encoding.UTF8,
                    "application/json")
            })
            {
                ingest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var response = await http.SendAsync(ingest);
                if (response.StatusCode != HttpStatusCode.Accepted)
                {
                    throw new InvalidOperationException($"浏览器标签页上报被拒绝：{(int)response.StatusCode}");
                }
            }

            shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Timeline;
            await shell.Timeline.NavigateToDateAsync(DateOnly.FromDateTime(DateTime.Now));
            await WaitUntilAsync(
                () => !shell.Timeline.IsLoading,
                TimeSpan.FromSeconds(20),
                "时间线仍在加载浏览器标签页事件");
            var tab = shell.Timeline.Events.FirstOrDefault(item =>
                item.Event.Source == SourceKind.BrowserTab &&
                item.Title.Contains("E2E 标签页", StringComparison.Ordinal));
            if (tab is null)
            {
                throw new InvalidOperationException("浏览器标签页事件没有写入时间线");
            }

            if (!tab.Event.Metadata.TryGetValue("browser.url", out var storedUrl) ||
                storedUrl.Contains("token", StringComparison.Ordinal) ||
                storedUrl.Contains('#', StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"浏览器标签页 URL 未脱敏：{storedUrl}");
            }

            await WaitAsync(settings.ToggleMcpEnabledCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            if (settings.McpEnabled)
            {
                throw new InvalidOperationException("本地 MCP 未关闭");
            }

            return $"tools={tools.GetArrayLength()} ingest={storedUrl} security=401/403 disabled";
        });

        await StepAsync("设置：立即清理媒体", async () =>
        {
            shell.ShowSettings(SettingsCategory.Data);
            if (shell.Data is null || !shell.Data.HasRetentionSweep)
            {
                throw new SkipStepException("保留清理服务未装配");
            }

            await WaitAsync(shell.Data.RunRetentionSweepCommand.ExecuteAsync(null), TimeSpan.FromSeconds(30));
            if (string.IsNullOrWhiteSpace(shell.Data.RetentionStatusMessage) ||
                shell.Data.RetentionStatusMessage.Contains("失败", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"媒体清理失败：{shell.Data.RetentionErrorMessage}");
            }

            return shell.Data.RetentionStatusMessage;
        });

        await StepAsync("设置：保留策略保存", async () =>
        {
            shell.ShowSettings(SettingsCategory.Data);
            if (shell.Data is null)
            {
                throw new SkipStepException("数据页未装配");
            }

            shell.Data.MediaRetentionDays = 14;
            await WaitAsync(shell.Data.SaveRetentionCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            if (string.IsNullOrWhiteSpace(shell.Data.RetentionStatusMessage) ||
                shell.Data.RetentionStatusMessage.Contains("失败", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"保留策略保存失败：{shell.Data.RetentionErrorMessage}");
            }

            return $"retention={shell.Data.MediaRetentionDays} status={shell.Data.RetentionStatusMessage}";
        });

        await StepAsync("回归：快捷键帮助打开", async () =>
        {
            shell.ToggleShortcutHelpCommand.Execute(null);
            await SettleAsync(window);
            if (!shell.IsShortcutHelpVisible)
            {
                throw new InvalidOperationException("快捷键帮助未打开");
            }

            return "f1=open";
        });

        await StepAsync("回归：快捷键帮助关闭", async () =>
        {
            shell.ToggleShortcutHelpCommand.Execute(null);
            await SettleAsync(window);
            if (shell.IsShortcutHelpVisible)
            {
                throw new InvalidOperationException("快捷键帮助未关闭");
            }

            return "f1=closed";
        });

        await StepAsync("回归：主题切换与暗色截图", async () =>
        {
            var before = shell.ThemeVariant;
            shell.ToggleThemeCommand.Execute(null);
            if (Equals(shell.ThemeVariant, before))
            {
                throw new InvalidOperationException("主题未切换");
            }

            var toggled = shell.ThemeVariant;
            await SettleAsync(window);
            // Render every workspace in the dark palette, not just the toggle's final state.
            for (var workspace = 0; workspace < 4; workspace++)
            {
                shell.SelectedWorkspaceIndex = workspace;
                await SettleAsync(window);
                TryRender(window, Path.Combine(directory, $"{index:00}-暗色-{workspace + 1}-{(WorkspaceKind)workspace}.png"));
            }

            shell.ShowSettings(SettingsCategory.General);
            SettingsWindow? darkSettings = null;
            await WaitUntilAsync(
                () => (darkSettings = FindOpenWindow<SettingsWindow>()) is not null,
                TimeSpan.FromSeconds(10),
                "暗色设置窗口未打开");
            await SettleAsync(window);
            TryRender(darkSettings!, Path.Combine(directory, $"{index:00}-暗色-设置.png"));
            darkSettings!.Close();

            shell.ToggleThemeCommand.Execute(null);
            if (!Equals(shell.ThemeVariant, before))
            {
                throw new InvalidOperationException($"主题未切回：{toggled} -> {shell.ThemeVariant}");
            }

            await SettleAsync(window);
            return $"theme={before}->{toggled}->{shell.ThemeVariant} workspaces=4";
        });

        await StepAsync("回归：最小窗口尺寸下四个工作区", async () =>
        {
            var originalWidth = window.Width;
            var originalHeight = window.Height;
            window.Width = 860;
            window.Height = 660;
            await SettleAsync(window);
            if (window.ClientSize.Width < 800 || window.ClientSize.Height < 500)
            {
                throw new InvalidOperationException(
                    $"最小窗口尺寸异常：{window.ClientSize.Width:0}x{window.ClientSize.Height:0}");
            }

            for (var workspace = 0; workspace < 4; workspace++)
            {
                shell.SelectedWorkspaceIndex = workspace;
                await SettleAsync(window);
                TryRender(window, Path.Combine(directory, $"{index:00}-最小尺寸-{workspace + 1}-{(WorkspaceKind)workspace}.png"));
            }

            window.Width = originalWidth;
            window.Height = originalHeight;
            await SettleAsync(window);
            return $"client={window.ClientSize.Width:0}x{window.ClientSize.Height:0} restored={originalWidth:0}x{originalHeight:0}";
        });

        await StepAsync("回归：语音页启停与降级说明", async () =>
        {
            shell.ShowSettings(SettingsCategory.Voice);
            var voice = shell.Voice ?? throw new InvalidOperationException("语音页未装配");
            if (string.IsNullOrWhiteSpace(voice.CapabilityText))
            {
                throw new InvalidOperationException("语音能力说明为空");
            }

            SettingsWindow? settings = null;
            await WaitUntilAsync(
                () => (settings = FindOpenWindow<SettingsWindow>()) is not null,
                TimeSpan.FromSeconds(10),
                "语音设置窗口未打开");

            if (!voice.IsEnabled)
            {
                await WaitAsync(voice.ToggleCommand.ExecuteAsync(null), TimeSpan.FromSeconds(15));
            }

            if (voice.IsEnabled)
            {
                // Provisioned host (helper + models + microphone permission): the real switch must
                // arm and disarm, and the page must return to the sleeping state.
                await WaitAsync(voice.ToggleCommand.ExecuteAsync(null), TimeSpan.FromSeconds(15));
                if (voice.IsEnabled || voice.StatusText != "语音休眠")
                {
                    throw new InvalidOperationException($"语音未正确关闭：{voice.StatusText}");
                }

                await SettleAsync(window);
                TryRender(settings!, Path.Combine(directory, $"{index:00}-语音页-已启用.png"));
                return $"mode=functional status={voice.StatusText} capability={voice.CapabilityText}";
            }

            // Unprovisioned host: the switch must stay off, explain the remediation on the page,
            // and still let the preference-only controls work. No silent skip.
            var reason = voice.ErrorMessage;
            if (string.IsNullOrWhiteSpace(reason))
            {
                throw new InvalidOperationException($"语音不可用但没有说明原因：{voice.CapabilityText}");
            }

            if (voice.StatusText != "语音休眠")
            {
                throw new InvalidOperationException($"语音未启用但状态不是休眠：{voice.StatusText}");
            }

            TextBlock? errorBlock = null;
            await WaitUntilAsync(
                () => (errorBlock = settings!.GetVisualDescendants().OfType<TextBlock>()
                    .FirstOrDefault(block => block.Text == reason)) is not null,
                TimeSpan.FromSeconds(10),
                "语音页没有渲染降级原因");
            if (!errorBlock!.IsEffectivelyVisible)
            {
                throw new InvalidOperationException("语音降级原因不可见");
            }

            await SettleAsync(window);
            TryRender(settings!, Path.Combine(directory, $"{index:00}-语音页-降级.png"));

            // Wake chime is a saved preference and must toggle without an armed session.
            var chime = voice.WakeChimeEnabled;
            await WaitAsync(voice.ToggleWakeChimeCommand.ExecuteAsync(null), TimeSpan.FromSeconds(10));
            if (voice.WakeChimeEnabled == chime)
            {
                throw new InvalidOperationException("唤醒提示音未切换");
            }

            await WaitAsync(voice.ToggleWakeChimeCommand.ExecuteAsync(null), TimeSpan.FromSeconds(10));
            if (voice.WakeChimeEnabled != chime)
            {
                throw new InvalidOperationException("唤醒提示音未恢复");
            }

            // Command audio either toggles or explains why it cannot; it must never do neither.
            var commandAudio = voice.RecordsCommandAudio;
            await WaitAsync(voice.ToggleCommandAudioCommand.ExecuteAsync(null), TimeSpan.FromSeconds(10));
            if (voice.RecordsCommandAudio == commandAudio && string.IsNullOrWhiteSpace(voice.ErrorMessage))
            {
                throw new InvalidOperationException("命令音频开关既未生效也未说明原因");
            }

            if (voice.RecordsCommandAudio != commandAudio)
            {
                await WaitAsync(voice.ToggleCommandAudioCommand.ExecuteAsync(null), TimeSpan.FromSeconds(10));
                if (voice.RecordsCommandAudio != commandAudio)
                {
                    throw new InvalidOperationException("命令音频开关未恢复");
                }
            }

            await WaitAsync(voice.RefreshHistoryCommand.ExecuteAsync(null), TimeSpan.FromSeconds(10));
            if (string.IsNullOrWhiteSpace(voice.CommandHistoryStatus))
            {
                throw new InvalidOperationException("语音命令历史没有状态说明");
            }

            return $"mode=degraded capability={voice.CapabilityText} reason={reason}";
        });

        await StepAsync("回归：退出确认可取消", async () =>
        {
            var quit = shell.RequestQuitCommand.ExecuteAsync(null);
            DialogWindow? dialog = null;
            await WaitUntilAsync(
                () => (dialog = FindOpenWindow<DialogWindow>()) is not null,
                TimeSpan.FromSeconds(10),
                "退出确认框未出现");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var cancel = dialog!.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(button => button.Name == "CancelButton")
                    ?? throw new InvalidOperationException("退出确认框缺少取消按钮");
                cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            });
            await WaitAsync(quit, TimeSpan.FromSeconds(20));
            if (shell.IsExitRequested || !window.IsVisible)
            {
                throw new InvalidOperationException("取消退出仍关闭了应用");
            }

            return "cancel=ok";
        });

        await StepAsync("回归：关闭仅隐藏、退出按钮可退出", () =>
        {
            if (!shell.RequestQuitCommand.CanExecute(null))
            {
                throw new InvalidOperationException("退出命令不可用");
            }

            window.Close();
            if (shell.IsExitRequested || window.IsVisible)
            {
                throw new InvalidOperationException("关闭窗口未正确隐藏");
            }

            window.ShowFromTray();
            if (!window.IsVisible)
            {
                throw new InvalidOperationException("无法重新显示窗口");
            }

            return Task.FromResult<string?>("close=hide show=ok quitCommand=ok");
        });

        string? backupArchivePath = null;
        string? backupArchiveKey = null;
        await StepAsync("N10 加密备份导出", async () =>
        {
            shell.ShowSettings(SettingsCategory.Data);
            if (shell.Data is null || !shell.Data.HasBackupSupport)
            {
                throw new SkipStepException("数据页或备份服务未装配");
            }

            var backupPath = Path.Combine(directory, "e2e-backup.zip");
            backupArchivePath = backupPath;
            shell.Data.SaveFilePicker = new E2ESaveFilePicker(backupPath);
            var backup = shell.Data.BackupCommand.ExecuteAsync(null);

            PromptDialogWindow? prompt = null;
            await WaitUntilAsync(
                () => (prompt = FindOpenWindow<PromptDialogWindow>()) is not null,
                TimeSpan.FromSeconds(15),
                "备份密钥对话框未出现");
            var promptViewModel = prompt!.DataContext as PromptDialogViewModel
                                  ?? throw new InvalidOperationException("备份密钥对话框缺少 ViewModel");
            var key = promptViewModel.Input;
            if (string.IsNullOrWhiteSpace(key))
            {
                throw new InvalidOperationException("备份密钥为空");
            }

            backupArchiveKey = key;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                promptViewModel.Acknowledged = true;
                var confirm = prompt.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(button => button.Name == "ConfirmButton")
                    ?? throw new InvalidOperationException("备份密钥对话框缺少主按钮");
                confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            });

            DialogWindow? exported = null;
            await WaitUntilAsync(
                () => (exported = FindOpenWindow<DialogWindow>()) is not null,
                TimeSpan.FromSeconds(30),
                "备份完成对话框未出现");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var confirm = exported!.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(button => button.Name == "ConfirmButton")
                    ?? throw new InvalidOperationException("备份完成对话框缺少主按钮");
                confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            });
            await WaitAsync(backup, TimeSpan.FromSeconds(60));
            if (!File.Exists(backupPath) || new FileInfo(backupPath).Length == 0)
            {
                throw new InvalidOperationException($"备份文件缺失：{shell.Data.BackupErrorMessage}");
            }

            return $"bytes={new FileInfo(backupPath).Length} keyLength={key.Length} status={shell.Data.BackupStatusMessage}";
        });

        await StepAsync("N10 备份恢复校验与取消", async () =>
        {
            shell.ShowSettings(SettingsCategory.Data);
            if (shell.Data is null)
            {
                throw new SkipStepException("数据页未装配");
            }

            if (backupArchivePath is null || backupArchiveKey is null)
            {
                throw new SkipStepException("备份步骤没有产生可恢复的归档");
            }

            shell.Data.OpenFilePicker = new E2EOpenFilePicker(backupArchivePath);
            var restore = shell.Data.RestoreCommand.ExecuteAsync(null);
            PromptDialogWindow? prompt = null;
            await WaitUntilAsync(
                () => (prompt = FindOpenWindow<PromptDialogWindow>()) is not null,
                TimeSpan.FromSeconds(15),
                "备份密钥输入框未出现");
            var promptViewModel = prompt!.DataContext as PromptDialogViewModel
                                  ?? throw new InvalidOperationException("备份密钥输入框缺少 ViewModel");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                promptViewModel.Input = backupArchiveKey;
                var confirm = prompt.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(button => button.Name == "ConfirmButton")
                    ?? throw new InvalidOperationException("备份密钥输入框缺少主按钮");
                confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            });
            // Validation succeeds and the command then asks for explicit confirmation before it
            // overwrites anything; the real user sees two dialogs (覆盖当前数据, then 需要重启).
            await WaitUntilAsync(
                () => shell.Data.HasPendingRestore,
                TimeSpan.FromSeconds(30),
                $"恢复未进入待确认：{shell.Data.BackupErrorMessage}");
            DialogWindow? confirmRestore = null;
            await WaitUntilAsync(
                () => (confirmRestore = FindOpenWindow<DialogWindow>()) is not null &&
                      (confirmRestore!.DataContext as DialogConfirmRequest)?.Title == "确认恢复",
                TimeSpan.FromSeconds(15),
                "恢复确认对话框未出现");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var confirm = confirmRestore!.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(button => button.Name == "ConfirmButton")
                    ?? throw new InvalidOperationException("恢复确认对话框缺少主按钮");
                confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            });

            await WaitUntilAsync(
                () => shell.Data.RestartAvailable,
                TimeSpan.FromSeconds(30),
                $"暂存恢复未提交：{shell.Data.BackupErrorMessage}");
            DialogWindow? restart = null;
            await WaitUntilAsync(
                () => (restart = FindOpenWindow<DialogWindow>()) is not null &&
                      (restart!.DataContext as DialogConfirmRequest)?.Title == "需要重启",
                TimeSpan.FromSeconds(15),
                "重启提示对话框未出现");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var later = restart!.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(button => button.Name == "CancelButton")
                    ?? throw new InvalidOperationException("重启提示对话框缺少稍后按钮");
                later.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            });
            await WaitAsync(restore, TimeSpan.FromSeconds(60));
            if (shell.Data.HasPendingRestore || !shell.Data.RestartAvailable)
            {
                throw new InvalidOperationException(
                    $"恢复未进入待重启状态：pending={shell.Data.HasPendingRestore} restart={shell.Data.RestartAvailable}");
            }

            // Changing your mind drops the staged archive so the next start keeps current data.
            await WaitAsync(shell.Data.CancelStagedRestoreCommand.ExecuteAsync(null), TimeSpan.FromSeconds(30));
            if (shell.Data.RestartAvailable ||
                !shell.Data.BackupStatusMessage.Contains("保持不变", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"取消暂存恢复失败：{shell.Data.BackupStatusMessage}");
            }

            return $"staged→restart-later→canceled {shell.Data.BackupStatusMessage}";
        });

        await StepAsync("N10 错误备份密钥提示并取消", async () =>
        {
            shell.ShowSettings(SettingsCategory.Data);
            if (shell.Data is null || backupArchivePath is null)
            {
                throw new SkipStepException("备份归档不可用");
            }

            shell.Data.OpenFilePicker = new E2EOpenFilePicker(backupArchivePath);
            var restore = shell.Data.RestoreCommand.ExecuteAsync(null);
            PromptDialogWindow? prompt = null;
            await WaitUntilAsync(
                () => (prompt = FindOpenWindow<PromptDialogWindow>()) is not null,
                TimeSpan.FromSeconds(15),
                "备份密钥输入框未出现");
            var promptViewModel = prompt!.DataContext as PromptDialogViewModel
                                  ?? throw new InvalidOperationException("备份密钥输入框缺少 ViewModel");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                promptViewModel.Input = "WRONG-KEY-0000";
                var confirm = prompt.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(button => button.Name == "ConfirmButton")
                    ?? throw new InvalidOperationException("备份密钥输入框缺少主按钮");
                confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            });

            // A wrong key must explain itself and offer a retry; the next prompt is cancelled.
            await WaitUntilAsync(
                () => shell.Data.BackupErrorMessage.Contains("密钥不正确", StringComparison.Ordinal),
                TimeSpan.FromSeconds(30),
                $"错误密钥未给出提示：{shell.Data.BackupErrorMessage}");
            var wrongKeyError = shell.Data.BackupErrorMessage;
            PromptDialogWindow? retry = null;
            await WaitUntilAsync(
                () => (retry = FindOpenWindow<PromptDialogWindow>()) is not null,
                TimeSpan.FromSeconds(15),
                "错误密钥后未提供重试");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var cancel = retry!.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(button => button.Name == "CancelButton")
                    ?? throw new InvalidOperationException("重试输入框缺少取消按钮");
                cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            });
            await WaitAsync(restore, TimeSpan.FromSeconds(30));
            if (shell.Data.HasPendingRestore ||
                shell.Data.RestartAvailable ||
                !shell.Data.BackupStatusMessage.Contains("已取消恢复", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"错误密钥取消后状态异常：{shell.Data.BackupStatusMessage} {shell.Data.BackupErrorMessage}");
            }

            return $"wrong-key→retry→canceled ({wrongKeyError})";
        });

        await StepAsync("回归：清空全部数据可取消", async () =>
        {
            shell.ShowSettings(SettingsCategory.Data);
            if (shell.Data is null)
            {
                throw new SkipStepException("数据页未装配");
            }

            var deleteAll = shell.Data.DeleteAllCommand.ExecuteAsync(null);
            PromptDialogWindow? prompt = null;
            await WaitUntilAsync(
                () => (prompt = FindOpenWindow<PromptDialogWindow>()) is not null,
                TimeSpan.FromSeconds(10),
                "清空全部数据确认框未出现");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var cancel = prompt!.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(button => button.Name == "CancelButton")
                    ?? throw new InvalidOperationException("清空数据确认框缺少取消按钮");
                cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            });
            await WaitAsync(deleteAll, TimeSpan.FromSeconds(20));
            if (shell.Data.HasPending ||
                shell.Data.DeleteStatusMessage.Contains("已清空", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("取消后仍执行了清空");
            }

            return $"cancel=ok status={shell.Data.DeleteStatusMessage}";
        });

        string? diagnosticsBeforeDelete = null;
        await StepAsync("回归：数据删除确认对话框", async () =>
        {
            shell.ShowSettings(SettingsCategory.Data);
            if (shell.Data is null)
            {
                throw new SkipStepException("数据页未装配");
            }

            diagnosticsBeforeDelete = shell.Diagnostics.DatabaseText;
            await RunWithConfirmationAsync(
                () => shell.Data.DeleteDateCommand.ExecuteAsync(null),
                TimeSpan.FromSeconds(30),
                "数据删除确认对话框未出现");
            if (shell.Data.HasPending)
            {
                throw new InvalidOperationException("确认后仍停留在待确认状态");
            }

            return $"status={shell.Data.DeleteStatusMessage}";
        });

        await StepAsync("回归：诊断与关于窗口打开时刷新", async () =>
        {
            var stale = diagnosticsBeforeDelete ?? shell.Diagnostics.DatabaseText;
            shell.ShowDiagnostics();
            DiagnosticsWindow? diagnostics = null;
            await WaitUntilAsync(
                () => (diagnostics = FindOpenWindow<DiagnosticsWindow>()) is not null,
                TimeSpan.FromSeconds(10),
                "诊断窗口未打开");
            await WaitUntilAsync(
                () => !string.Equals(shell.Diagnostics.DatabaseText, stale, StringComparison.Ordinal),
                TimeSpan.FromSeconds(20),
                "诊断窗口打开后仍显示删除前的快照");
            if (!shell.Diagnostics.DatabaseText.Contains("正常", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"诊断健康摘要异常：{shell.Diagnostics.DatabaseText}");
            }

            shell.OpenAboutCommand.Execute(null);
            AboutDialogWindow? about = null;
            await WaitUntilAsync(
                () => (about = FindOpenWindow<AboutDialogWindow>()) is not null,
                TimeSpan.FromSeconds(10),
                "关于窗口未打开");
            var aboutViewModel = about!.DataContext as AboutViewModel
                                 ?? throw new InvalidOperationException("关于窗口缺少 ViewModel");
            await WaitUntilAsync(
                () => string.Equals(
                    aboutViewModel.DiagnosticsSummary,
                    shell.Diagnostics.DatabaseText,
                    StringComparison.Ordinal),
                TimeSpan.FromSeconds(20),
                "关于窗口未跟随诊断刷新");
            about.Close();
            diagnostics!.Close();
            return $"stale→{shell.Diagnostics.DatabaseText}";
        });

        await StepAsync("回归：设置窗口十分类", async () =>
        {
            shell.ShowSettings(SettingsCategory.General);
            SettingsWindow? settings = null;
            await WaitUntilAsync(
                () => (settings = FindOpenWindow<SettingsWindow>()) is not null,
                TimeSpan.FromSeconds(10),
                "设置窗口未打开");
            var viewModel = shell.SettingsWindow;
            if (viewModel.Categories.Count != 10)
            {
                throw new InvalidOperationException($"设置分类数量不符：{viewModel.Categories.Count}");
            }

            for (var i = 0; i < viewModel.Categories.Count; i++)
            {
                var expected = viewModel.Categories[i];
                viewModel.SelectedCategoryIndex = i;
                await WaitUntilAsync(
                    () => viewModel.SelectedCategory?.Key == expected.Key &&
                          viewModel.CurrentCategoryViewModel is not null &&
                          !string.IsNullOrWhiteSpace(viewModel.CurrentCategoryTitle),
                    TimeSpan.FromSeconds(10),
                    $"设置分类未切换：{expected.Key}");
                await SettleAsync(window);
                TryRender(settings!, Path.Combine(directory, $"{index:00}-设置-{i + 1}-{expected.Key}.png"));
            }

            settings!.Close();
            await WaitUntilAsync(() => FindOpenWindow<SettingsWindow>() is null, TimeSpan.FromSeconds(10), "设置窗口未关闭");
            return "categories=10";
        });

        await StepAsync("回归：诊断窗口五标签", async () =>
        {
            shell.ShowDiagnostics();
            DiagnosticsWindow? diagnostics = null;
            await WaitUntilAsync(
                () => (diagnostics = FindOpenWindow<DiagnosticsWindow>()) is not null,
                TimeSpan.FromSeconds(10),
                "诊断窗口未打开");
            for (var i = 0; i < 5; i++)
            {
                diagnostics!.SelectedTabIndex = i;
                await SettleAsync(window);
                if (diagnostics.SelectedTabIndex != i)
                {
                    throw new InvalidOperationException($"诊断标签未切换：{i}");
                }

                TryRender(diagnostics, Path.Combine(directory, $"{index:00}-诊断-{i + 1}.png"));
            }

            diagnostics!.Close();
            return "tabs=5";
        });

        await StepAsync("诊断：脱敏预览与导出", async () =>
        {
            shell.ShowDiagnostics();
            DiagnosticsWindow? diagnostics = null;
            await WaitUntilAsync(
                () => (diagnostics = FindOpenWindow<DiagnosticsWindow>()) is not null,
                TimeSpan.FromSeconds(10),
                "诊断窗口未打开");
            // Opening the window refreshes the snapshot; the preview button is disabled until it lands.
            await WaitUntilAsync(
                () => !shell.Diagnostics.IsLoading,
                TimeSpan.FromSeconds(30),
                "诊断刷新未完成");
            await WaitAsync(shell.Diagnostics.GeneratePreviewCommand.ExecuteAsync(null), TimeSpan.FromSeconds(30));
            if (!shell.Diagnostics.HasExportPreview || !shell.Diagnostics.CanExportPreview)
            {
                throw new InvalidOperationException($"诊断预览未生成：{shell.Diagnostics.ExportStatusText}");
            }

            var path = Path.Combine(directory, "diagnostics-export.md");
            shell.Diagnostics.SaveFilePicker = new E2ESaveFilePicker(path);
            await WaitAsync(shell.Diagnostics.ExportPreviewCommand.ExecuteAsync(null), TimeSpan.FromSeconds(60));
            if (!File.Exists(path) || new FileInfo(path).Length == 0)
            {
                throw new InvalidOperationException($"诊断导出缺失：{shell.Diagnostics.ExportStatusText}");
            }

            diagnostics!.Close();
            return $"bytes={new FileInfo(path).Length} status={shell.Diagnostics.ExportStatusText}";
        });

        await StepAsync("回归：关于窗口", async () =>
        {
            shell.OpenAboutCommand.Execute(null);
            AboutDialogWindow? about = null;
            await WaitUntilAsync(
                () => (about = FindOpenWindow<AboutDialogWindow>()) is not null,
                TimeSpan.FromSeconds(10),
                "关于窗口未打开");
            await SettleAsync(window);
            TryRender(about!, Path.Combine(directory, $"{index:00}-关于窗口.png"));
            about!.Close();
            return "version/data/license";
        });

        await StepAsync("回归：首启向导可重新打开并跳过", async () =>
        {
            await WaitAsync(shell.OpenOnboardingCommand.ExecuteAsync(null), TimeSpan.FromSeconds(10));
            await WaitUntilAsync(
                () => shell.IsOnboardingVisible && shell.Onboarding?.IsPermissionsStep == true,
                TimeSpan.FromSeconds(10),
                "首启向导未重新打开");
            if (!shell.CaptureStatus.Contains("正在本机采集", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"重新打开向导后采集状态错误：{shell.CaptureStatus}");
            }

            var permissionsBefore = shell.Onboarding!.Permissions.Count;
            await ClickButtonAsync(window, "重新检查首启权限");
            await WaitUntilAsync(
                () => shell.Onboarding!.Permissions.Count > 0 &&
                      shell.Onboarding.Permissions.Count == permissionsBefore,
                TimeSpan.FromSeconds(10),
                "重新检查首启权限后条目数变化");

            await WaitAsync(shell.Onboarding!.SkipCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            await WaitUntilAsync(() => !shell.IsOnboardingVisible, TimeSpan.FromSeconds(10), "跳过首启向导后未关闭");
            if (!shell.ShowOnboardingHint)
            {
                throw new InvalidOperationException("跳过首启后没有显示未完成提示");
            }

            return $"state={shell.Onboarding.State} hint={shell.ShowOnboardingHint} capture={shell.CaptureStatus}";
        });

        await StepAsync("回归：清空全部本地数据（真实确认）", async () =>
        {
            shell.ShowSettings(SettingsCategory.Data);
            if (shell.Data is null)
            {
                throw new SkipStepException("数据页未装配");
            }

            // The full E2E normally runs with live capture. Pause it before purging so the
            // "timeline is empty" assertion measures the purge, not a frame captured a moment
            // later. The screenshot chain is asserted at manual-snapshot time instead: today's
            // media is already deleted by the date-purge step above.
            await shell.Diagnostics.RefreshAsync();
            var mediaBefore = ParseEncryptedMediaCount(shell.Diagnostics.DatabaseText);

            if (!shell.Capture.IsPaused)
            {
                await WaitAsync(shell.Capture.TogglePauseCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            }

            if (!shell.Capture.IsPaused)
            {
                throw new InvalidOperationException("清空前未能暂停采集");
            }

            var deleteAll = shell.Data.DeleteAllCommand.ExecuteAsync(null);
            PromptDialogWindow? prompt = null;
            await WaitUntilAsync(
                () => (prompt = FindOpenWindow<PromptDialogWindow>()) is not null,
                TimeSpan.FromSeconds(10),
                "清空数据确认框未出现");
            var promptViewModel = prompt!.DataContext as PromptDialogViewModel
                                  ?? throw new InvalidOperationException("清空数据确认框缺少 ViewModel");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                promptViewModel.Input = "删除全部";
                var confirm = prompt.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(button => button.Name == "ConfirmButton")
                    ?? throw new InvalidOperationException("清空数据确认框缺少主按钮");
                confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            });
            await WaitAsync(deleteAll, TimeSpan.FromSeconds(90));
            if (shell.Data.HasPending ||
                !shell.Data.DeleteStatusMessage.Contains("已清空", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"清空未完成：{shell.Data.DeleteStatusMessage} {shell.Data.DeleteErrorMessage}");
            }

            shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Timeline;
            await WaitAsync(shell.Timeline.RefreshCommand.ExecuteAsync(null), TimeSpan.FromSeconds(30));
            if (shell.Timeline.Events.Count != 0)
            {
                throw new InvalidOperationException($"清空后时间线仍有 {shell.Timeline.Events.Count} 条记录");
            }

            return $"{shell.Data.DeleteStatusMessage}（快照媒体 {capturedMediaCount} 个；清空前媒体 {mediaBefore} 个）";
        });

        var reportPath = Path.Combine(directory, "report.md");
        var failures = steps.Count(step => !step.Passed);
        var skipped = steps.Count(step => step.Skipped);
        var exitCode = failures == 0 ? 0 : 1;
        await File.WriteAllTextAsync(
            reportPath,
            BuildReport(steps, failures, skipped, directory),
            CancellationToken.None);
        Console.WriteLine(
            $"ui-e2e: steps={steps.Count} failed={failures} skipped={skipped} report={reportPath}");
        Console.Out.Flush();

        // Real-desktop teardown (capture sources, audio device, tray) can block indefinitely and
        // the UI dispatcher stops pumping once the lifetime shuts down. Schedule a deterministic
        // hard exit on a pool thread first so a stuck shutdown can never hang CI, then ask the
        // lifetime to stop gracefully (it normally wins the race).
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            Environment.Exit(exitCode);
        });
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                shutdown(exitCode);
            }
            catch (Exception ex)
            {
                // 工具宿主退出路径：关闭失败不应掩盖原退出码，仅记录异常类型。
                AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                    "Tools.UiE2ERunner.Shutdown", ex);
            }
        });
        return exitCode;
    }

    /// <summary>Finds the visible button carrying this accessibility name.</summary>
    private static Button FindButton(Window window, string automationName) =>
        window.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(button =>
                button.IsEffectivelyVisible &&
                string.Equals(AutomationProperties.GetName(button), automationName, StringComparison.Ordinal))
        ?? throw new InvalidOperationException($"找不到可见按钮：{automationName}");

    /// <summary>Finds the text box carrying this accessibility name.</summary>
    private static TextBox FindTextBox(Window window, string automationName) =>
        window.GetVisualDescendants().OfType<TextBox>()
            .FirstOrDefault(box =>
                string.Equals(AutomationProperties.GetName(box), automationName, StringComparison.Ordinal))
        ?? throw new InvalidOperationException($"找不到输入框：{automationName}");

    /// <summary>
    /// Activates a button through its accessibility Invoke pattern — the same path a screen
    /// reader or keyboard user triggers. Executes the bound command and toggle state, unlike
    /// raising <see cref="Button.ClickEvent"/> directly.
    /// </summary>
    private static async Task ClickButtonAsync(Window window, string automationName)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var button = FindButton(window, automationName);
            if (!button.IsEffectivelyEnabled)
            {
                throw new InvalidOperationException($"按钮不可用：{automationName}");
            }

            new ButtonAutomationPeer(button).Invoke();
        });
    }

    /// <summary>
    /// Sends a key press through the same steps as Avalonia's raw-input manager: walk KeyBindings
    /// from the focused element up to the window, then raise the routed event on the focus target.
    /// Raising KeyDown on the window alone would bypass KeyBindings entirely.
    /// </summary>
    private static async Task RaiseKeyAsync(Window window, Key key, KeyModifiers modifiers = KeyModifiers.None)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var args = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = key,
                KeyModifiers = modifiers
            };
            IInputElement source = window.FocusManager?.GetFocusedElement() ?? window;
            for (var visual = source as Visual; visual is not null && !args.Handled; visual = visual.GetVisualParent())
            {
                if (visual is not IInputElement element)
                {
                    continue;
                }

                foreach (var binding in element.KeyBindings)
                {
                    if (args.Handled)
                    {
                        break;
                    }

                    binding.TryHandle(args);
                }
            }

            if (!args.Handled && source is Interactive interactive)
            {
                interactive.RaiseEvent(args);
            }
        });
    }

    /// <summary>Raises a routed KeyDown on a focused control (e.g. Enter inside the search box).</summary>
    private static async Task RaiseKeyAsync(Control target, Key key)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            target.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = key,
                KeySymbol = key == Key.Enter ? "\r" : string.Empty
            });
        });
    }

    /// <summary>
    /// Starts a command that opens a confirmation dialog, waits for the dialog window, clicks its
    /// primary button, then waits for the original command. Real input semantics, no test bypass.
    /// </summary>
    private static async Task RunWithConfirmationAsync(Func<Task> action, TimeSpan timeout, string missingDialogMessage)
    {
        var command = action();
        DialogWindow? dialog = null;
        await WaitUntilAsync(
            () => (dialog = FindOpenWindow<DialogWindow>()) is not null,
            TimeSpan.FromSeconds(10),
            missingDialogMessage);

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var confirm = dialog!.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(button => button.Name == "ConfirmButton");
            if (confirm is null)
            {
                throw new InvalidOperationException("确认对话框缺少主按钮");
            }

            confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        });
        await WaitAsync(command, timeout);
    }

    private static T? FindOpenWindow<T>() where T : Window =>
        (Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)
        ?.Windows
        .OfType<T>()
        .LastOrDefault(window => window.IsVisible);

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, string message)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(100);
        }

        throw new InvalidOperationException(message);
    }

    private static async Task<T?> WaitAsync<T>(Task<T> task, TimeSpan timeout)
    {
        try
        {
            return await task.WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            return default;
        }
    }

    private static async Task WaitAsync(Task task, TimeSpan timeout) =>
        await task.WaitAsync(timeout);

    /// <summary>Lets layout, styling and the render pass settle so the screenshot is stable.</summary>
    private static async Task SettleAsync(MainWindow window)
    {
        await Task.Delay(300);
        window.InvalidateVisual();
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
        await Task.Delay(150);
    }

    /// <summary>Renders the real window using the live Skia renderer; null when unsupported.</summary>
    private static string? TryRender(Window window, string path)
    {
        try
        {
            var width = (int)Math.Round(window.ClientSize.Width);
            var height = (int)Math.Round(window.ClientSize.Height);
            if (width <= 0 || height <= 0)
            {
                return null;
            }

            var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
            bitmap.Render(window);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            bitmap.Save(path, new PngBitmapEncoderOptions());
            return path;
        }
        catch
        {
            return null;
        }
    }

    private static string BuildReport(
        IReadOnlyList<StepResult> steps,
        int failures,
        int skipped,
        string directory)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# 真实 UI 端到端测试报告");
        builder.AppendLine();
        builder.AppendLine(CultureInfo.InvariantCulture, $"- 时间：{TimeProvider.System.GetLocalNow():yyyy-MM-dd HH:mm:ss zzz}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"- 平台：{System.Runtime.InteropServices.RuntimeInformation.OSDescription}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"- 结论：{(failures == 0 ? "通过" : "失败")}（步骤 {steps.Count}，失败 {failures}，跳过 {skipped}）");
        builder.AppendLine(CultureInfo.InvariantCulture, $"- 输出目录：`{directory}`");
        builder.AppendLine();
        builder.AppendLine("| # | 步骤 | 结果 | 详情 | 截图 |");
        builder.AppendLine("|---|---|---|---|---|");
        var index = 0;
        foreach (var step in steps)
        {
            index++;
            var result = !step.Passed ? "❌ 失败" : step.Skipped ? "⏭ 跳过" : "✅ 通过";
            var shot = step.Screenshot is null
                ? "-"
                : $"`{Path.GetFileName(step.Screenshot)}`";
            builder.AppendLine(CultureInfo.InvariantCulture,
                $"| {index} | {step.Name} | {result} | {Escape(step.Detail)} | {shot} |");
        }

        return builder.ToString();
    }

    private static string Escape(string value) =>
        value.Replace("|", "\\|", StringComparison.Ordinal).Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal);

    /// <summary>Extracts "N 个加密媒体" from the diagnostics database summary; -1 when absent.</summary>
    private static int ParseEncryptedMediaCount(string text)
    {
        const string marker = " 个加密媒体";
        var index = text.IndexOf(marker, StringComparison.Ordinal);
        if (index < 0)
        {
            return -1;
        }

        var separator = text.LastIndexOf('·', index);
        var numeric = text[(separator + 1)..index].Trim();
        return int.TryParse(numeric, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count)
            ? count
            : -1;
    }

    private static string Slug(string name)
    {
        var builder = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            builder.Append(char.IsLetterOrDigit(ch) ? ch : '-');
        }

        return builder.ToString().Trim('-');
    }

    /// <summary>E2E replacement for the native save dialog; keeps the real export pipeline.</summary>
    private sealed class E2ESaveFilePicker(string path) : ISaveFilePicker
    {
        public Task<SaveFileSelection?> PickSaveFileAsync(
            string suggestedFileName,
            IReadOnlyList<SaveFileType> types) =>
            Task.FromResult<SaveFileSelection?>(new SaveFileSelection(path, Path.GetExtension(path).TrimStart('.')));
    }

    /// <summary>E2E replacement for the native open dialog; the restore pipeline stays real.</summary>
    private sealed class E2EOpenFilePicker(string path) : IOpenFilePicker
    {
        public Task<string?> PickOpenFileAsync(string title, IReadOnlyList<SaveFileType> types) =>
            Task.FromResult<string?>(path);
    }

    private sealed class SkipStepException(string message) : Exception(message);
}
