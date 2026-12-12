using System.Collections.ObjectModel;
using AiAssistant.Application.Diagnostics;
using AiAssistant.Application.Ports;
using AiAssistant.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiAssistant.Desktop.ViewModels;

/// <summary>
/// Meeting review over derived slices. The list and transcript come from local events; the model
/// summary is requested explicitly and every kept conclusion carries clickable evidence.
/// </summary>
public sealed class MeetingsViewModel : ObservableObject, IDisposable
{
    private readonly IMeetingReviewService _meetings;
    private readonly IClock _clock;

    /// <summary>Set by the shell after construction so deep links use one shared hub.</summary>
    public ShellNavigationHub? Navigation { get; set; }
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _refreshCts;
    private CancellationTokenSource? _summaryCts;
    private DateTimeOffset? _selectedDate;
    private MeetingSliceItem? _selectedMeeting;
    private string _statusMessage = string.Empty;
    private string _summaryStatus = string.Empty;
    private bool _hasSummary;
    private bool _isSummaryDegraded;
    private bool _isLoading;
    private bool _isSummarizing;
    private bool _disposed;

    public MeetingsViewModel(IMeetingReviewService meetings, IClock clock, ShellNavigationHub? navigation = null)
    {
        _meetings = meetings ?? throw new ArgumentNullException(nameof(meetings));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        Navigation = navigation;
        _selectedDate = new DateTimeOffset(_clock.LocalNow.Date, _clock.LocalNow.Offset);
        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => !IsLoading);
        GenerateSummaryCommand = new AsyncRelayCommand(GenerateSummaryAsync, CanGenerateSummary);
        ConfigureModelCommand = new RelayCommand(
            () => Navigation?.RequestSettings(SettingsCategory.Model),
            () => !CanSummarize);
        CanSummarize = _meetings.CanSummarize;
    }

    public IRelayCommand ConfigureModelCommand { get; }

    public ObservableCollection<MeetingSliceItem> Meetings { get; } = [];

    public ObservableCollection<MeetingSummaryPointItem> SummaryPoints { get; } = [];

    public IAsyncRelayCommand RefreshCommand { get; }

    public IAsyncRelayCommand GenerateSummaryCommand { get; }

    public event EventHandler<EvidenceNavigationRequest>? EvidenceNavigationRequested;

    public DateTimeOffset? SelectedDate
    {
        get => _selectedDate;
        set
        {
            if (!SetProperty(ref _selectedDate, value))
            {
                return;
            }

            _ = RefreshAsync();
        }
    }

    public MeetingSliceItem? SelectedMeeting
    {
        get => _selectedMeeting;
        set
        {
            if (!SetProperty(ref _selectedMeeting, value))
            {
                return;
            }

            ResetSummary();
            OnPropertyChanged(nameof(HasSelectedMeeting));
            GenerateSummaryCommand.NotifyCanExecuteChanged();
        }
    }

    public bool HasSelectedMeeting => SelectedMeeting is not null;

    public bool HasMeetings => Meetings.Count > 0;

    public bool CanSummarize { get; }

    public bool HasSummary
    {
        get => _hasSummary;
        private set
        {
            if (SetProperty(ref _hasSummary, value))
            {
                OnPropertyChanged(nameof(SummaryButtonText));
            }
        }
    }

    /// <summary>After a summary exists the same button regenerates rather than creating one.</summary>
    public string SummaryButtonText => HasSummary ? "重新生成摘要" : "生成摘要";

    public bool IsSummaryDegraded
    {
        get => _isSummaryDegraded;
        private set => SetProperty(ref _isSummaryDegraded, value);
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value))
            {
                RefreshCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool IsSummarizing
    {
        get => _isSummarizing;
        private set
        {
            if (SetProperty(ref _isSummarizing, value))
            {
                GenerateSummaryCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public string SummaryStatus
    {
        get => _summaryStatus;
        private set
        {
            if (SetProperty(ref _summaryStatus, value))
            {
                OnPropertyChanged(nameof(HasSummaryStatus));
            }
        }
    }

    public string SummaryEmptyTitle => CanSummarize
        ? "尚未生成摘要"
        : "未配置可用模型";

    public string SummaryEmptyText => CanSummarize
        ? "点击「生成摘要」，模型只会使用本片段中的转录与窗口证据，并保留引用。"
        : "会议片段与转录仍保留在本地。配置模型并授权后，可生成带证据回链的摘要。";

    public bool HasSummaryStatus => !string.IsNullOrWhiteSpace(SummaryStatus);

    public async Task InitializeAsync()
    {
        if (_disposed)
        {
            return;
        }

        await RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        if (_disposed)
        {
            return;
        }

        _refreshCts?.Cancel();
        _refreshCts?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _refreshCts = cts;
        IsLoading = true;
        StatusMessage = "正在整理会议片段…";
        try
        {
            var date = DateOnly.FromDateTime((SelectedDate ?? _clock.LocalNow).LocalDateTime);
            var selectedId = SelectedMeeting?.Slice.Id;
            var slices = await _meetings.ListMeetingsAsync(date, cts.Token);
            if (!ReferenceEquals(_refreshCts, cts))
            {
                return;
            }

            Meetings.Clear();
            foreach (var slice in slices)
            {
                Meetings.Add(new MeetingSliceItem(slice, e => EvidenceNavigationRequested?.Invoke(
                    this,
                    new EvidenceNavigationRequest(e.LocalDate, e.EventId))));
            }

            SelectedMeeting = selectedId is null
                ? Meetings.FirstOrDefault()
                : Meetings.FirstOrDefault(item => item.Slice.Id == selectedId) ?? Meetings.FirstOrDefault();
            StatusMessage = Meetings.Count == 0
                ? "这一天没有识别到会议。可在时间线把一段活动标记为会议。"
                : $"找到 {Meetings.Count} 个会议片段；自动识别只根据窗口标题、浏览器会议域名与转录证据。";
            OnPropertyChanged(nameof(HasMeetings));
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Superseded by a newer date or page close.
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StatusMessage = "读取会议片段失败，请稍后重试。";
            SuppressedExceptionLog.Trace("Desktop.MeetingsViewModel.Refresh", ex);
        }
        finally
        {
            if (ReferenceEquals(_refreshCts, cts))
            {
                IsLoading = false;
            }
        }
    }

    private bool CanGenerateSummary() =>
        SelectedMeeting is not null && CanSummarize && !IsSummarizing;

    private async Task GenerateSummaryAsync()
    {
        if (SelectedMeeting is null || !CanSummarize || IsSummarizing)
        {
            return;
        }

        _summaryCts?.Cancel();
        _summaryCts?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _summaryCts = cts;
        IsSummarizing = true;
        SummaryStatus = "正在生成摘要…";
        try
        {
            var summary = await _meetings.SummarizeAsync(SelectedMeeting.Slice, cts.Token);
            if (!ReferenceEquals(_summaryCts, cts))
            {
                return;
            }

            SummaryPoints.Clear();
            if (summary.Degraded)
            {
                HasSummary = false;
                IsSummaryDegraded = true;
                SummaryStatus = summary.DegradedReason switch
                {
                    "uncited-model-output" => "模型未引用任何证据，未生成摘要；请查看下方转录片段。",
                    "no-evidence" => "该片段没有可用于摘要的文本证据。",
                    _ => "模型暂不可用；片段与转录仍保留，稍后可重试。"
                };
                return;
            }

            IsSummaryDegraded = false;
            HasSummary = summary.Points.Count > 0;
            SummaryStatus = HasSummary
                ? $"由 {summary.ModelId} 生成；每条结论都可点击回链到时间线证据。"
                : "模型没有给出可引用的结论。";
            foreach (var point in summary.Points)
            {
                SummaryPoints.Add(new MeetingSummaryPointItem(
                    point,
                    e => EvidenceNavigationRequested?.Invoke(
                        this,
                        new EvidenceNavigationRequest(e.LocalDate, e.EventId))));
            }

            OnPropertyChanged(nameof(HasSummaryStatus));
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // A new selection or page close cancels the in-flight request.
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            IsSummaryDegraded = true;
            SummaryStatus = "生成摘要失败，请稍后重试；片段与转录仍保留。";
            SuppressedExceptionLog.Trace("Desktop.MeetingsViewModel.Summarize", ex);
        }
        finally
        {
            if (ReferenceEquals(_summaryCts, cts))
            {
                IsSummarizing = false;
            }
        }
    }

    private void ResetSummary()
    {
        _summaryCts?.Cancel();
        _summaryCts?.Dispose();
        _summaryCts = null;
        IsSummarizing = false;
        SummaryPoints.Clear();
        HasSummary = false;
        IsSummaryDegraded = false;
        SummaryStatus = string.Empty;
        OnPropertyChanged(nameof(HasSummaryStatus));
        OnPropertyChanged(nameof(SummaryEmptyTitle));
        OnPropertyChanged(nameof(SummaryEmptyText));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _refreshCts?.Cancel();
        _refreshCts?.Dispose();
        _refreshCts = null;
        _lifetime.Cancel();
        _lifetime.Dispose();
        _summaryCts?.Cancel();
        _summaryCts?.Dispose();
        _summaryCts = null;
    }
}
