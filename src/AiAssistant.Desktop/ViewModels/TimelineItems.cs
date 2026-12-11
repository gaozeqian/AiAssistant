using System.Globalization;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;

namespace AiAssistant.Desktop.ViewModels;

/// <summary>Stateless display projection of a timeline date.</summary>
public sealed record TimelineDateItem(DateOnly Date)
{
    // The panel is Chinese-only: format the weekday with zh-CN so an English OS locale does not
    // render "2026年11月22日 Sunday" in the date picker.
    private static readonly CultureInfo DisplayCulture = CultureInfo.GetCultureInfo("zh-CN");

    public string DisplayName => Date.ToString("yyyy年MM月dd日 dddd", DisplayCulture);
}

/// <summary>Stateless display projection of one activity event.</summary>
public sealed class TimelineEventItem(ActivityEvent activityEvent)
{
    public ActivityEvent Event { get; } = activityEvent ?? throw new ArgumentNullException(nameof(activityEvent));

    public string TimeText => Event.Timestamp.ToCapturedLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture);

    public string AppName => Event.AppName;

    public string Title => string.IsNullOrWhiteSpace(Event.WindowTitle) ? Event.AppName : Event.WindowTitle;

    public string SourceText => Event.Source switch
    {
        SourceKind.WindowActivity => "窗口活动",
        SourceKind.ScreenFrame => "屏幕快照",
        SourceKind.FileActivity => "文件活动",
        SourceKind.MicrophoneAudio => "麦克风",
        SourceKind.BrowserTab => "浏览器",
        SourceKind.SystemControl => "控制记录",
        _ => "其他"
    };

    public string? DetailText => Event.Summary ?? Event.ExtractedText;

    public bool HasDetailText => !string.IsNullOrWhiteSpace(DetailText);

    public bool HasMedia => Event.MediaRef is not null;

    /// <summary>True when sensitive text was detected and the screenshot was withheld entirely.</summary>
    public bool IsMediaSuppressed =>
        Event.Metadata.TryGetValue(Application.Ports.SensitiveMediaMetadata.MediaSuppressed, out var value) &&
        value == "1";

    /// <summary>Explains a masked or withheld screenshot without exposing the sensitive text.</summary>
    public string? SensitiveMediaText
    {
        get
        {
            if (Event.Metadata.TryGetValue(
                    Application.Ports.SensitiveMediaMetadata.MaskRectangles,
                    out var rectangles) &&
                !string.IsNullOrWhiteSpace(rectangles))
            {
                var count = rectangles.Split(';', StringSplitOptions.RemoveEmptyEntries).Length;
                return $"已遮罩 {count} 处敏感区域（密码、密钥或证件）";
            }

            return IsMediaSuppressed ? "含敏感内容，截图未保存；事件文字仍已脱敏" : null;
        }
    }

    public bool HasSensitiveMediaText => SensitiveMediaText is not null;

    /// <summary>Which monitor the frame came from, when the capture adapter recorded one.</summary>
    public string? DisplayText =>
        Event.Metadata.TryGetValue(Application.Ports.ScreenCaptureMetadata.DisplayName, out var name) &&
        !string.IsNullOrWhiteSpace(name)
            ? $"显示器 {name}"
            : null;

    public bool HasDisplayText => DisplayText is not null;

    public string CapturedTimeText => Event.Timestamp.ToCapturedLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.CurrentCulture);

    /// <summary>
    /// Human-readable duration for events that carry an explicit end. A merged row spans the
    /// earliest start to the latest end of its originals; ordinary captures usually have none.
    /// </summary>
    public string? DurationText => Event.EndedAtUtc is not { } ended
        ? null
        : $"持续 {FormatDuration(ended - Event.Timestamp.OccurredAtUtc)}";

    public bool HasDuration => DurationText is not null;

    public bool IsMerged => Event.Metadata.ContainsKey(EventMergeMetadata.VersionKey);

    /// <summary>An automatic meeting anchor only makes sense for window/browser/transcript rows.</summary>
    public bool CanBeMeetingAnchor =>
        Event.Source is SourceKind.WindowActivity or SourceKind.BrowserTab or SourceKind.MicrophoneAudio;

    public bool IsMeetingMarked { get; private set; } = MeetingMetadata.IsManual(activityEvent.Metadata);

    public void SetMeetingMarked(bool marked) => IsMeetingMarked = marked;

    /// <summary>Explains where the original evidence went; shown only on derived merge rows.</summary>
    public string? MergeInfoText => !IsMerged
        ? null
        : Event.Metadata.TryGetValue(EventMergeMetadata.SourceCountKey, out var count) &&
          int.TryParse(count, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? $"由 {parsed} 条相邻记录合并；原文与媒体仍保留在原记录中，撤销合并即可查看。"
            : "由相邻记录合并；原文与媒体仍保留在原记录中，撤销合并即可查看。";

    public bool HasMergeInfo => MergeInfoText is not null;

    public string MediaSizeText => Event.MediaRef is null ? string.Empty : $"{Event.MediaRef.PlaintextLength / 1024d:F1} KB · 仅在选中时解密";

    private static string FormatDuration(TimeSpan span)
    {
        if (span <= TimeSpan.Zero)
        {
            return "不足 1 秒";
        }

        if (span.TotalMinutes < 1)
        {
            return $"{Math.Max(1, (int)Math.Round(span.TotalSeconds))} 秒";
        }

        return span.TotalHours < 1
            ? $"{Math.Round(span.TotalMinutes)} 分钟"
            : $"{(int)span.TotalHours} 小时 {span.Minutes} 分钟";
    }
}
