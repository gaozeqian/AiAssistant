using System.Globalization;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using CommunityToolkit.Mvvm.Input;

namespace AiAssistant.Desktop.ViewModels;

public sealed class CapabilityItem(
    CapabilityState capability,
    CapabilityAction? action = null,
    IRelayCommand? executeCommand = null)
{
    public string KindText => KindLabel(capability.Kind);

    public static string KindLabel(CapabilityKind kind) => kind switch
    {
        CapabilityKind.ScreenCapture => "屏幕采集",
        CapabilityKind.WindowActivity => "窗口活动",
        CapabilityKind.FileActivity => "文件活动",
        CapabilityKind.AudioCapture => "音频采集",
        CapabilityKind.AccessibilityText => "无障碍文本",
        CapabilityKind.Ocr => "OCR",
        CapabilityKind.GlobalHotkey => "全局热键",
        CapabilityKind.SystemTray => "系统托盘",
        CapabilityKind.AutoStart => "开机自启",
        CapabilityKind.KeyStore => "系统密钥库",
        CapabilityKind.VectorSearch => "向量检索",
        CapabilityKind.WakeWord => "唤醒词",
        CapabilityKind.ModelGateway => "本机模型",
        _ => kind.ToString()
    };

    public string StatusText => capability.Status switch
    {
        CapabilityStatus.Supported => "可用",
        CapabilityStatus.PermissionRequired => "需要权限",
        CapabilityStatus.Degraded => "降级",
        CapabilityStatus.Unavailable => "不可用",
        CapabilityStatus.DisabledByPolicy => "策略禁用",
        _ => "未知"
    };

    public string Summary => capability.Summary;

    /// <summary>Only a supported capability may claim that nothing needs doing.</summary>
    public string RemediationHint => capability.RemediationHint
        ?? (capability.Status == CapabilityStatus.Supported ? "无需额外操作" : "暂无可执行操作");

    public bool NeedsAttention => capability.Status is not CapabilityStatus.Supported;

    public CapabilityAction? Action { get; } = action;

    /// <summary>Only offer a button when the follow-up can actually be carried out on this platform.</summary>
    public bool NeedsAction => Action is not null && CapabilityActionResolver.IsAvailable(Action);

    public string ActionLabel => Action?.Label ?? string.Empty;

    public IRelayCommand? ActionCommand { get; } = executeCommand;
}

/// <summary>One row in the public-cloud consent audit trail; metadata only, never event content.</summary>
public sealed class ConsentHistoryItem(PublicCloudConsentAuditEntry entry)
{
    public string TimeText => entry.OccurredAtUtc.ToLocalTime()
        .ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture);

    public bool Granted => entry.Granted;

    public string ActionText => entry.Granted ? "授予" : "撤销";

    public string Detail => entry.Detail;
}

public sealed class ReportJobItem(ReportJob job)
{
    public string DateText => job.Kind == ReportJobKind.Weekly
        ? $"周报 · {job.TargetDate:yyyy-MM-dd}"
        : job.TargetDate.ToString("yyyy-MM-dd", CultureInfo.CurrentCulture);

    public string StatusText => job.Status switch
    {
        ReportJobStatus.Pending => "等待执行",
        ReportJobStatus.Running => "执行中",
        ReportJobStatus.Completed => "已完成",
        ReportJobStatus.SkippedAlreadyExists => "已跳过",
        ReportJobStatus.Failed => "失败",
        _ => "未知"
    };

    /// <summary>Drives the shell's failure badge; a skipped or completed job is not a failure.</summary>
    public bool IsFailed => job.Status == ReportJobStatus.Failed;

    public string AttemptText => $"第 {job.Attempts} 次";

    public string CreatedText => job.CreatedAtUtc.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.CurrentCulture);
}

public sealed class DiagnosticLogItem(DiagnosticLogEntry entry)
{
    /// <summary>LogLevel 的名称字符串归一成四档语气，只用于列级别配色。</summary>
    private enum Tone
    {
        Information,
        Verbose,
        Warning,
        Error
    }

    private Tone Severity => entry.Level switch
    {
        "Warning" or "Warn" => Tone.Warning,
        // Critical 与 Error 同为失败，颜色不再细分，文字仍分别显示「严重」「错误」。
        "Error" or "Critical" or "Fatal" => Tone.Error,
        "Debug" or "Trace" => Tone.Verbose,
        _ => Tone.Information
    };

    public string TimeText => entry.TimestampUtc.ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.CurrentCulture);
    public string LevelText => entry.Level switch
    {
        "Information" or "Info" => "信息",
        "Warning" or "Warn" => "警告",
        "Error" => "错误",
        "Critical" or "Fatal" => "严重",
        "Debug" => "调试",
        "Trace" => "跟踪",
        _ => entry.Level
    };

    /// <summary>调试/跟踪属于噪声级别：弱化显示，让信息以上的行先被看到。</summary>
    public bool IsVerboseLevel => Severity == Tone.Verbose;

    public bool IsWarningLevel => Severity == Tone.Warning;

    public bool IsErrorLevel => Severity == Tone.Error;

    public string CategoryText => entry.Category;
    public string MessageText => entry.SanitizedMessage;
}

public sealed record ModelTierOption(string Value, string Label);

public sealed record ModelThinkingLevelOption(string Value, string Label);

/// <summary>Quick-fill hint for a local runtime or an OpenAI-compatible service. Never fills a model name.</summary>
public sealed record ModelPresetOption(
    string Label,
    string Tier,
    string BaseUrl,
    string ModelPlaceholder,
    string BaseUrlPlaceholder);
