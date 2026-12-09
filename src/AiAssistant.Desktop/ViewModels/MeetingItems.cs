using System.Globalization;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using CommunityToolkit.Mvvm.Input;

namespace AiAssistant.Desktop.ViewModels;

/// <summary>Display projection of one derived meeting slice.</summary>
public sealed class MeetingSliceItem
{
    public MeetingSliceItem(MeetingSlice slice, Action<MeetingEvidence> navigate)
    {
        Slice = slice ?? throw new ArgumentNullException(nameof(slice));
        ArgumentNullException.ThrowIfNull(navigate);
        Transcripts = slice.Transcripts
            .Select(item => new MeetingEvidenceItem(item, navigate))
            .ToArray();
    }

    public MeetingSlice Slice { get; }

    public string Title => Slice.Title;

    public string TimeRangeText =>
        $"{Slice.StartedAtUtc.ToLocalTime():HH:mm}–{Slice.EndedAtUtc.ToLocalTime():HH:mm}";

    public string DurationText => FormatDuration(Slice.Duration);

    public string AppsText => Slice.Apps.Count == 0 ? "未知应用" : string.Join("、", Slice.Apps);

    public string MetaText => $"{TimeRangeText} · {DurationText} · {AppsText}";

    public bool IsManual => Slice.IsManual;

    public string BadgeText => IsManual ? "手动标记" : "自动识别";

    public string DetectionText => string.Join("；", Slice.DetectionReasons);

    public int TranscriptCount => Slice.Transcripts.Count;

    public string TranscriptCountText => TranscriptCount == 0 ? "暂无转录" : $"转录 {TranscriptCount} 条";

    public bool HasTranscripts => Transcripts.Count > 0;

    public IReadOnlyList<MeetingEvidenceItem> Transcripts { get; }

    private static string FormatDuration(TimeSpan span)
    {
        if (span.TotalMinutes < 1)
        {
            return "不足 1 分钟";
        }

        return span.TotalHours < 1
            ? $"{Math.Round(span.TotalMinutes, MidpointRounding.AwayFromZero):0} 分钟"
            : $"{(int)span.TotalHours} 小时 {span.Minutes} 分钟";
    }
}

/// <summary>One transcript row or citation chip; both navigate to the exact timeline row.</summary>
public sealed class MeetingEvidenceItem
{
    public MeetingEvidenceItem(MeetingEvidence evidence, Action<MeetingEvidence> navigate)
    {
        Evidence = evidence ?? throw new ArgumentNullException(nameof(evidence));
        ArgumentNullException.ThrowIfNull(navigate);
        OpenCommand = new RelayCommand(() => navigate(Evidence));
    }

    public MeetingEvidence Evidence { get; }

    public IRelayCommand OpenCommand { get; }

    public string TimeText => Evidence.OccurredAtUtc.ToLocalTime().ToString("HH:mm", CultureInfo.CurrentCulture);

    public string AppName => Evidence.AppName;

    public string Title => string.IsNullOrWhiteSpace(Evidence.WindowTitle)
        ? Evidence.AppName
        : Evidence.WindowTitle;

    public string? Text => Evidence.Text;

    public bool HasText => !string.IsNullOrWhiteSpace(Text);

    public string SourceText => Evidence.Source switch
    {
        SourceKind.MicrophoneAudio => "转录",
        SourceKind.BrowserTab => "浏览器",
        _ => "窗口"
    };

    public string ChipText => $"{TimeText} · {SourceText}";
}

/// <summary>One model conclusion plus the evidence tokens that survived citation validation.</summary>
public sealed class MeetingSummaryPointItem
{
    public MeetingSummaryPointItem(MeetingSummaryPoint point, Action<MeetingEvidence> navigate)
    {
        ArgumentNullException.ThrowIfNull(point);
        Text = point.Text;
        Evidence = point.Evidence
            .Select(item => new MeetingEvidenceItem(item, navigate))
            .ToArray();
    }

    public string Text { get; }

    public IReadOnlyList<MeetingEvidenceItem> Evidence { get; }

    public bool HasEvidence => Evidence.Count > 0;
}
