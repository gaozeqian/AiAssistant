using System.Globalization;
using System.Text.Json;
using AiAssistant.Application.Ports;
using AiAssistant.Application.UseCases;
using AiAssistant.Core.Domain;

namespace AiAssistant.Voice;

public enum VoiceCommandKind
{
    Unknown = 0,
    GenerateReport = 1,
    PauseCapture = 2,
    ResumeCapture = 3,
    OpenTimeline = 4,
    OpenReports = 5,
    ExitApplication = 6,
    Confirm = 7,
    Cancel = 8,
    AskQuestion = 9,
    OpenSearch = 10,
    OpenCapture = 11,
    OpenVoice = 12,
    OpenData = 13,
    OpenDiagnostics = 14,
    GenerateWeeklyReport = 15,
    CaptureSnapshot = 16,
    OpenWeeklyReports = 17,
    Help = 18
}

public sealed record ParsedVoiceCommand(
    VoiceCommandKind Kind,
    string Transcript,
    string Feedback,
    bool RequiresConfirmation,
    string ParamsJson = "{}",
    string? Question = null,
    DateOnly? Date = null);

internal sealed class VoiceCommandParser
{
    private static readonly string[] ConfirmPhrases = ["确认", "确定", "是的", "执行", "好的", "可以"];
    private static readonly string[] CancelPhrases = ["取消", "不用了", "不用", "算了", "停止", "不要"];
    private static readonly string[] QuestionPrefixes = ["问一下", "请问", "查询", "搜索", "问"];
    private static readonly string[] NavigationPrefixes =
        ["打开", "查看", "显示", "进入", "切换到", "切到", "回到", "去"];

    public static ParsedVoiceCommand Parse(string? transcript, IClock? clock = null)
    {
        var raw = transcript?.Trim() ?? string.Empty;
        var normalized = new string(raw.Where(ch => !char.IsWhiteSpace(ch) && !char.IsPunctuation(ch)).ToArray());
        if (string.IsNullOrEmpty(normalized))
        {
            return Unknown(raw, "没有听清，请再说一次。");
        }

        if (IsAnyOf(normalized, ConfirmPhrases))
        {
            return new ParsedVoiceCommand(VoiceCommandKind.Confirm, raw, "已确认。", false);
        }

        if (IsAnyOf(normalized, CancelPhrases))
        {
            return new ParsedVoiceCommand(VoiceCommandKind.Cancel, raw, "已取消。", false);
        }

        if (IsHelpRequest(normalized))
        {
            return new ParsedVoiceCommand(VoiceCommandKind.Help, raw, VoiceCommandGuide.SpokenHelp, false);
        }

        // Navigation runs before the action verbs so "打开采集" never toggles the capture pump.
        if (TryBuildNavigation(normalized, raw) is { } navigation)
        {
            return navigation;
        }

        var today = DateOnly.FromDateTime((clock ?? new SystemClock()).LocalNow.LocalDateTime.Date);

        if (Contains(normalized, "周报") && Contains(normalized, "生成", "写", "总结", "做", "出一"))
        {
            var anchor = ResolveWeeklyAnchor(normalized, today);
            return new ParsedVoiceCommand(
                VoiceCommandKind.GenerateWeeklyReport,
                raw,
                "正在生成周报。",
                false,
                SerializeDate(anchor),
                Date: anchor);
        }

        if (Contains(normalized, "日报") && Contains(normalized, "生成", "写", "总结", "做", "出一"))
        {
            var date = ResolveDailyDate(normalized, today);
            return new ParsedVoiceCommand(
                VoiceCommandKind.GenerateReport,
                raw,
                "正在生成日报。",
                false,
                SerializeDate(date),
                Date: date);
        }

        if (Contains(
                normalized,
                "立即采集", "马上采集", "现在采集", "立刻采集",
                "立即截图", "马上截图", "截屏", "截图", "截个屏", "截个图", "拍屏"))
        {
            return new ParsedVoiceCommand(VoiceCommandKind.CaptureSnapshot, raw, "正在立即采集。", false);
        }

        if (IsAnyOf(normalized, "暂停", "暂停一下", "先停一下") ||
            (Contains(normalized, "暂停", "停止", "不要", "别") && Contains(normalized, "采集", "记录", "跟踪")))
        {
            return new ParsedVoiceCommand(VoiceCommandKind.PauseCapture, raw, "已暂停采集。", false);
        }

        if (IsAnyOf(normalized, "继续", "恢复", "继续吧", "恢复吧") ||
            (Contains(normalized, "恢复", "继续", "开始") && Contains(normalized, "采集", "记录", "跟踪")))
        {
            return new ParsedVoiceCommand(VoiceCommandKind.ResumeCapture, raw, "已恢复采集。", false);
        }

        // "退出" alone is accepted, but "退出采集" must not close the app: only the explicit
        // application nouns reach the (still confirmed) exit path.
        if (IsAnyOf(normalized, "退出", "退出吧") ||
            Contains(normalized, "退出应用", "退出程序", "退出软件", "关闭应用", "关闭程序", "关闭软件"))
        {
            return new ParsedVoiceCommand(
                VoiceCommandKind.ExitApplication,
                raw,
                "退出应用需要再次确认，请说确认或取消。",
                true);
        }

        var question = ExtractQuestion(normalized);
        if (question is not null)
        {
            return new ParsedVoiceCommand(
                VoiceCommandKind.AskQuestion,
                raw,
                "正在检索本地证据。",
                false,
                JsonSerializer.Serialize(new { question }),
                question);
        }

        return Unknown(raw, "暂不支持该命令。说“帮助”可听命令清单，或以“问一下”开头提问。");
    }

    private static ParsedVoiceCommand? TryBuildNavigation(string normalized, string raw)
    {
        if (!NavigationPrefixes.Any(prefix => normalized.StartsWith(prefix, StringComparison.Ordinal)))
        {
            return null;
        }

        // Weekly first: "打开周报" must not fall into the daily-report branch.
        if (Contains(normalized, "周报"))
        {
            return Navigation(VoiceCommandKind.OpenWeeklyReports, raw, "正在打开周报。");
        }

        if (Contains(normalized, "日报", "报告"))
        {
            return Navigation(VoiceCommandKind.OpenReports, raw, "正在打开日报。");
        }

        if (Contains(normalized, "时间线", "时间轴"))
        {
            return Navigation(VoiceCommandKind.OpenTimeline, raw, "正在打开时间线。");
        }

        if (Contains(normalized, "检索", "搜索", "问答", "证据"))
        {
            return Navigation(VoiceCommandKind.OpenSearch, raw, "正在打开检索。");
        }

        if (Contains(normalized, "采集", "隐私", "黑名单"))
        {
            return Navigation(VoiceCommandKind.OpenCapture, raw, "正在打开采集页。");
        }

        if (Contains(normalized, "语音", "唤醒"))
        {
            return Navigation(VoiceCommandKind.OpenVoice, raw, "正在打开语音页。");
        }

        if (Contains(normalized, "数据", "导出", "备份", "保留"))
        {
            return Navigation(VoiceCommandKind.OpenData, raw, "正在打开数据页。");
        }

        if (Contains(normalized, "诊断", "日志", "模型"))
        {
            return Navigation(VoiceCommandKind.OpenDiagnostics, raw, "正在打开诊断页。");
        }

        return null;
    }

    private static ParsedVoiceCommand Navigation(VoiceCommandKind kind, string raw, string feedback) =>
        new(kind, raw, feedback, false);

    private static bool IsHelpRequest(string normalized) =>
        IsAnyOf(
            normalized,
            "帮助",
            "帮助一下",
            "使用帮助",
            "你能做什么",
            "能做什么",
            "你能干什么",
            "你会做什么",
            "你会干什么",
            "有哪些命令",
            "有什么命令",
            "支持哪些命令",
            "命令列表",
            "使用说明",
            "怎么用");

    private static DateOnly ResolveDailyDate(string normalized, DateOnly today)
    {
        if (Contains(normalized, "前天"))
        {
            return today.AddDays(-2);
        }

        return Contains(normalized, "昨天", "昨日") ? today.AddDays(-1) : today;
    }

    private static DateOnly ResolveWeeklyAnchor(string normalized, DateOnly today) =>
        Contains(normalized, "上周", "上星期", "上个星期", "前一周") ? today.AddDays(-7) : today;

    private static string SerializeDate(DateOnly date) =>
        JsonSerializer.Serialize(new { date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) });

    /// <summary>Only fixed trigger phrases open free-form Q&amp;A, so the wake window never becomes always-on recording.</summary>
    private static string? ExtractQuestion(string normalized)
    {
        foreach (var prefix in QuestionPrefixes)
        {
            if (!normalized.StartsWith(prefix, StringComparison.Ordinal) || normalized.Length <= prefix.Length + 1)
            {
                continue;
            }

            var question = normalized[prefix.Length..];
            return question.Length >= 2 ? question : null;
        }

        return null;
    }

    private static bool Contains(string text, params string[] words) =>
        words.Any(word => text.Contains(word, StringComparison.Ordinal));

    private static bool IsAnyOf(string text, params string[] phrases) =>
        phrases.Contains(text, StringComparer.Ordinal);

    private static ParsedVoiceCommand Unknown(string transcript, string feedback) =>
        new(VoiceCommandKind.Unknown, transcript, feedback, false);
}

public sealed record VoiceCommandOutcome(bool Handled, string Feedback);

public sealed class VoiceCommandRouter(
    ReportUseCase reportUseCase,
    CaptureControlUseCase captureControl,
    IVoiceViewNavigator navigator,
    IClock clock,
    EvidenceSearchUseCase? evidence = null)
{
    /// <summary>
    /// Local models can need far longer than the voice command window. Bounding the Q&amp;A call
    /// below that window guarantees a spoken answer instead of the generic "command timed out"
    /// path, which used to leave the session silent and stranded.
    /// </summary>
    public TimeSpan QuestionTimeout { get; init; } = TimeSpan.FromSeconds(20);

    public async Task<VoiceCommandOutcome> ExecuteAsync(ParsedVoiceCommand command, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        switch (command.Kind)
        {
            case VoiceCommandKind.GenerateReport:
                {
                    var today = clock.Now().LocalDate;
                    var date = command.Date ?? today;
                    var ticket = await reportUseCase.RequestAsync(
                        date,
                        false,
                        ReportTriggerSource.VoiceCommand,
                        ct);
                    var label = date == today ? "今天" : $"{date.Month}月{date.Day}日";
                    return new VoiceCommandOutcome(
                        true,
                        ticket.DeduplicatedExistingJob
                            ? $"{label}的日报已有待处理任务。"
                            : $"{label}的日报任务已排队，完成后可在日报页查看。");
                }

            case VoiceCommandKind.GenerateWeeklyReport:
                {
                    var anchor = command.Date ?? clock.Now().LocalDate;
                    var (weekStart, _) = RangeReportUseCase.WeekContaining(anchor);
                    var ticket = await reportUseCase.RequestWeeklyAsync(
                        anchor,
                        false,
                        ReportTriggerSource.VoiceCommand,
                        ct);
                    return new VoiceCommandOutcome(
                        true,
                        ticket.DeduplicatedExistingJob
                            ? "本周已有一条未完成的周报任务。"
                            : $"周报任务已排队（{weekStart.Month}月{weekStart.Day}日起），完成后可在日报页切到周报查看。");
                }

            case VoiceCommandKind.PauseCapture:
                if (captureControl.IsPaused)
                {
                    return new VoiceCommandOutcome(true, "采集本来就是暂停状态。");
                }

                await captureControl.PauseAsync("语音命令", ct);
                return new VoiceCommandOutcome(true, "已暂停采集。");

            case VoiceCommandKind.ResumeCapture:
                if (!captureControl.IsPaused)
                {
                    return new VoiceCommandOutcome(true, "采集正在进行。");
                }

                await captureControl.ResumeAsync(ct);
                return new VoiceCommandOutcome(true, "已恢复采集。");

            case VoiceCommandKind.CaptureSnapshot:
                if (captureControl.IsPaused)
                {
                    return new VoiceCommandOutcome(true, "采集已暂停，先说“恢复采集”。");
                }

                await captureControl.CaptureSnapshotNowAsync(ct);
                return new VoiceCommandOutcome(true, "已触发一次立即采集。");

            case VoiceCommandKind.OpenTimeline:
            case VoiceCommandKind.OpenSearch:
            case VoiceCommandKind.OpenReports:
            case VoiceCommandKind.OpenWeeklyReports:
            case VoiceCommandKind.OpenCapture:
            case VoiceCommandKind.OpenVoice:
            case VoiceCommandKind.OpenData:
            case VoiceCommandKind.OpenDiagnostics:
                navigator.Show(NavigationTargetFor(command.Kind));
                return new VoiceCommandOutcome(true, $"已打开{PageLabel(command.Kind)}。");

            case VoiceCommandKind.Help:
                return new VoiceCommandOutcome(true, VoiceCommandGuide.SpokenHelp);

            case VoiceCommandKind.ExitApplication:
                navigator.RequestExit();
                return new VoiceCommandOutcome(true, "正在退出应用。");

            case VoiceCommandKind.Confirm:
                return new VoiceCommandOutcome(false, "当前没有待确认的操作。");

            case VoiceCommandKind.Cancel:
                return new VoiceCommandOutcome(false, "当前没有待取消的操作。");

            case VoiceCommandKind.AskQuestion:
                return await AnswerQuestionAsync(command, ct);

            default:
                return new VoiceCommandOutcome(false, command.Feedback);
        }
    }

    private static VoiceNavigationTarget NavigationTargetFor(VoiceCommandKind kind) => kind switch
    {
        VoiceCommandKind.OpenTimeline => VoiceNavigationTarget.Timeline,
        VoiceCommandKind.OpenSearch => VoiceNavigationTarget.Search,
        VoiceCommandKind.OpenReports => VoiceNavigationTarget.DailyReports,
        VoiceCommandKind.OpenWeeklyReports => VoiceNavigationTarget.WeeklyReports,
        VoiceCommandKind.OpenCapture => VoiceNavigationTarget.Capture,
        VoiceCommandKind.OpenVoice => VoiceNavigationTarget.Voice,
        VoiceCommandKind.OpenData => VoiceNavigationTarget.Data,
        VoiceCommandKind.OpenDiagnostics => VoiceNavigationTarget.Diagnostics,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static string PageLabel(VoiceCommandKind kind) => kind switch
    {
        VoiceCommandKind.OpenTimeline => "时间线",
        VoiceCommandKind.OpenSearch => "检索",
        VoiceCommandKind.OpenReports => "日报",
        VoiceCommandKind.OpenWeeklyReports => "周报",
        VoiceCommandKind.OpenCapture => "采集页",
        VoiceCommandKind.OpenVoice => "语音页",
        VoiceCommandKind.OpenData => "数据页",
        VoiceCommandKind.OpenDiagnostics => "诊断页",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    /// <summary>Voice Q&amp;A reuses the exact same evidence use case as the search panel; no separate answer logic.</summary>
    private async Task<VoiceCommandOutcome> AnswerQuestionAsync(ParsedVoiceCommand command, CancellationToken ct)
    {
        if (evidence is null)
        {
            return new VoiceCommandOutcome(false, "问答暂不可用，请打开检索面板。");
        }

        var question = command.Question ?? command.Transcript;
        if (string.IsNullOrWhiteSpace(question))
        {
            return new VoiceCommandOutcome(false, "没有听清问题，请再说一次。");
        }

        using var questionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        questionCts.CancelAfter(QuestionTimeout);
        EvidenceQaAnswer answer;
        try
        {
            answer = await evidence.AskRecentAsync(question, days: 7, questionCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The local model spent the whole voice budget. The retrieved evidence is still
            // verifiable, so speak the matching records instead of "timed out, say it again".
            return await AnswerFromEvidenceAsync(question, ct);
        }

        if (!answer.HasEvidence)
        {
            return new VoiceCommandOutcome(true, "没有找到可验证的本地证据，暂不回答。");
        }

        var text = answer.Answer.Replace('\r', ' ').Replace('\n', ' ').Trim();
        // Spoken answers stay short on purpose: every character costs synthesis plus playback time
        // inside the command window, and the full answer is still visible in the search panel.
        var feedback = text.Length <= 50 ? text : text[..50] + "…";
        return new VoiceCommandOutcome(true, feedback);
    }

    /// <summary>
    /// Model-free fallback for the voice budget. Reading back the top matches keeps the command
    /// useful when a large local model is still thinking after the Q&amp;A window closes.
    /// </summary>
    private async Task<VoiceCommandOutcome> AnswerFromEvidenceAsync(string question, CancellationToken ct)
    {
        if (evidence is null)
        {
            return new VoiceCommandOutcome(false, "本地模型响应超时，请稍后再问。");
        }

        try
        {
            var (from, to) = evidence.DefaultRange(7);
            var result = await evidence.SearchAsync(question, from, to, ct);
            if (result.Evidence.Count == 0)
            {
                return new VoiceCommandOutcome(true, "本地模型响应超时，也没有找到可验证的本地记录。");
            }

            var top = result.Evidence
                .Take(2)
                .Select(item => $"{item.AppName}：{item.Title}");
            return new VoiceCommandOutcome(true, $"模型响应超时。相关记录：{string.Join("；", top)}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new VoiceCommandOutcome(true, "本地模型响应超时，请稍后再问，或打开检索面板查看证据。");
        }
    }
}
