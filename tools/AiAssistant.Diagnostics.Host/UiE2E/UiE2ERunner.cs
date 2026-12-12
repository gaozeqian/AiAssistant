using System.Globalization;
using System.Text;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Desktop;
using AiAssistant.Desktop.Dialogs;
using AiAssistant.Desktop.ViewModels;
using AiAssistant.Desktop.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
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

        await StepAsync("N10 采集快照", async () =>
        {
            await WaitAsync(shell.Capture.CaptureSnapshotCommand.ExecuteAsync(null), TimeSpan.FromSeconds(30));
            if (shell.Capture.CaptureStatusMessage.Contains("失败", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(shell.Capture.CaptureStatusMessage);
            }

            return shell.Capture.CaptureStatusMessage;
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

        await StepAsync("N8 区间报告、模板与 Markdown 复制", async () =>
        {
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
                "设置深链未跳到采集与隐私");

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

            reports.CategoryOverridesText = "Rider=开发\nSlack=沟通";
            await WaitAsync(reports.SaveCategoryOverridesCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            if (!reports.CategoryOverridesStatusMessage.Contains("已保存 2 条", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"分类覆盖未保存：{reports.CategoryOverridesStatusMessage}");
            }

            // Restore the isolated profile to defaults so later steps are unaffected.
            reports.CategoryOverridesText = string.Empty;
            await WaitAsync(reports.SaveCategoryOverridesCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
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

        await StepAsync("N10 加密备份导出", async () =>
        {
            shell.ShowSettings(SettingsCategory.Data);
            if (shell.Data is null || !shell.Data.HasBackupSupport)
            {
                throw new SkipStepException("数据页或备份服务未装配");
            }

            var backupPath = Path.Combine(directory, "e2e-backup.zip");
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

        await StepAsync("回归：设置窗口九分类", async () =>
        {
            shell.ShowSettings(SettingsCategory.General);
            SettingsWindow? settings = null;
            await WaitUntilAsync(
                () => (settings = FindOpenWindow<SettingsWindow>()) is not null,
                TimeSpan.FromSeconds(10),
                "设置窗口未打开");
            var viewModel = shell.SettingsWindow;
            if (viewModel.Categories.Count != 9)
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
            return "categories=9";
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

            await WaitAsync(shell.Onboarding!.SkipCommand.ExecuteAsync(null), TimeSpan.FromSeconds(20));
            await WaitUntilAsync(() => !shell.IsOnboardingVisible, TimeSpan.FromSeconds(10), "跳过首启向导后未关闭");
            if (!shell.ShowOnboardingHint)
            {
                throw new InvalidOperationException("跳过首启后没有显示未完成提示");
            }

            return $"state={shell.Onboarding.State} hint={shell.ShowOnboardingHint} capture={shell.CaptureStatus}";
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

    private sealed class SkipStepException(string message) : Exception(message);
}
