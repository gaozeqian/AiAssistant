using AiAssistant.Application.Ports;
using AiAssistant.Core.Exceptions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiAssistant.Desktop.ViewModels;

/// <summary>
/// 「隐私与控制」page section for the two opt-in evidence channels that used to be environment-only.
/// A channel pinned by an environment variable stays visible but inert and explains which variable owns it.
/// </summary>
public sealed class PrivacyChannelViewModel : ObservableObject
{
    private const string UnavailableDetail = "当前运行时未接入证据通道开关。";
    private const string FailureDetail = "操作未完成，请检查数据目录权限或剩余磁盘空间。";

    private readonly IPrivacyChannelControl? _control;
    private bool _isBusy;
    private bool _meetingTranscriptionEnabled;
    private bool _browserTabIngestEnabled;
    private bool _meetingTranscriptionLocked;
    private bool _browserTabIngestLocked;
    private string _meetingTranscriptionDetail = string.Empty;
    private string _browserTabIngestDetail = string.Empty;

    public PrivacyChannelViewModel(IPrivacyChannelControl? control)
    {
        _control = control;
        ToggleMeetingTranscriptionCommand = new AsyncRelayCommand(ToggleMeetingTranscriptionAsync);
        ToggleBrowserTabIngestCommand = new AsyncRelayCommand(ToggleBrowserTabIngestAsync);
        if (_control is null)
        {
            _meetingTranscriptionDetail = UnavailableDetail;
            _browserTabIngestDetail = UnavailableDetail;
        }
        else
        {
            Refresh();
        }
    }

    public IAsyncRelayCommand ToggleMeetingTranscriptionCommand { get; }

    public IAsyncRelayCommand ToggleBrowserTabIngestCommand { get; }

    public bool IsAvailable => _control is not null;

    public bool MeetingTranscriptionEnabled
    {
        get => _meetingTranscriptionEnabled;
        private set => SetProperty(ref _meetingTranscriptionEnabled, value);
    }

    public bool CanToggleMeetingTranscription => IsAvailable && !_meetingTranscriptionLocked && !_isBusy;

    public string MeetingTranscriptionDetail
    {
        get => _meetingTranscriptionDetail;
        private set => SetProperty(ref _meetingTranscriptionDetail, value);
    }

    public bool BrowserTabIngestEnabled
    {
        get => _browserTabIngestEnabled;
        private set => SetProperty(ref _browserTabIngestEnabled, value);
    }

    public bool CanToggleBrowserTabIngest => IsAvailable && !_browserTabIngestLocked && !_isBusy;

    public string BrowserTabIngestDetail
    {
        get => _browserTabIngestDetail;
        private set => SetProperty(ref _browserTabIngestDetail, value);
    }

    /// <summary>Re-reads both channels from the live options, e.g. after startup finished wiring them.</summary>
    public void Refresh()
    {
        ApplyMeetingState(null);
        ApplyBrowserState(null);
    }

    private Task ToggleMeetingTranscriptionAsync() =>
        ToggleAsync(PrivacyChannel.MeetingTranscription, !MeetingTranscriptionEnabled);

    private Task ToggleBrowserTabIngestAsync() =>
        ToggleAsync(PrivacyChannel.BrowserTabIngest, !BrowserTabIngestEnabled);

    private async Task ToggleAsync(PrivacyChannel channel, bool enable)
    {
        if (_control is null || _isBusy)
        {
            return;
        }

        _isBusy = true;
        OnPropertyChanged(nameof(CanToggleMeetingTranscription));
        OnPropertyChanged(nameof(CanToggleBrowserTabIngest));
        string? failure = null;
        try
        {
            if (!_control.GetState(channel).LockedByEnvironment)
            {
                await _control.SetEnabledAsync(channel, enable, CancellationToken.None);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or AiAssistantDomainException)
        {
            failure = FailureDetail;
        }
        finally
        {
            _isBusy = false;
            ApplyState(channel, failure);
            OnPropertyChanged(nameof(CanToggleMeetingTranscription));
            OnPropertyChanged(nameof(CanToggleBrowserTabIngest));
        }
    }

    private void ApplyState(PrivacyChannel channel, string? detailOverride)
    {
        if (_control is null)
        {
            return;
        }

        if (channel == PrivacyChannel.MeetingTranscription)
        {
            ApplyMeetingState(detailOverride);
        }
        else
        {
            ApplyBrowserState(detailOverride);
        }
    }

    private void ApplyMeetingState(string? detailOverride)
    {
        if (_control is null)
        {
            return;
        }

        var state = _control.GetState(PrivacyChannel.MeetingTranscription);
        _meetingTranscriptionLocked = state.LockedByEnvironment;
        MeetingTranscriptionEnabled = state.Enabled;
        MeetingTranscriptionDetail = detailOverride ?? state.Detail;
    }

    private void ApplyBrowserState(string? detailOverride)
    {
        if (_control is null)
        {
            return;
        }

        var state = _control.GetState(PrivacyChannel.BrowserTabIngest);
        _browserTabIngestLocked = state.LockedByEnvironment;
        BrowserTabIngestEnabled = state.Enabled;
        BrowserTabIngestDetail = detailOverride ?? state.Detail;
    }
}
