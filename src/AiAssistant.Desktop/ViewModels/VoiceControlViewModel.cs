using System.Collections.ObjectModel;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiAssistant.Desktop.ViewModels;

public sealed class VoiceControlViewModel : ObservableObject, IUnsavedChangesSource, IDisposable
{
    /// <summary>
    /// The page is a review surface, not a log browser: only the latest few commands are shown, and
    /// the whole page scrolls instead of a scrollbar inside the card.
    /// </summary>
    public const int CommandHistoryLimit = 5;

    private readonly IVoiceSession _session;
    private readonly IVoiceCommandLog? _commandLog;
    private readonly ICommandAudioPlayer? _commandAudioPlayer;
    private readonly IUserPreferencesAdmin? _preferences;
    private readonly IClock _clock;
    private bool _isEnabled;
    private bool _isBusy;
    private bool _isReplaying;
    private bool _wakeChimeEnabled = true;
    private VoiceEngineOption _selectedAsrEngine = new("sherpa", "sherpa-onnx（默认，低延迟）");
    private string _whisperModelPath = string.Empty;
    private string _voiceSettingsStatusMessage = string.Empty;
    private VoiceSessionState _lastState = VoiceSessionState.Sleeping;
    private string _statusText = "语音休眠";
    private string _capabilityText = "尚未检查语音能力";
    private string _lastTranscript = "尚无语音命令";
    private string _lastFeedback = "启用后说“你好时光”唤醒";
    private string _errorMessage = string.Empty;
    private bool _recordsCommandAudio;
    private string _commandAudioStatus = "命令音频仅驻留内存，不落盘。";

    // 已保存的识别引擎设置：用于提示"有未保存的修改"，避免切页时静默丢弃。
    private string _savedAsrEngineValue = "sherpa";
    private string _savedWhisperModelPath = string.Empty;
    private string _commandHistoryStatus = "尚无命令记录。启用语音后说「你好时光」开始。";
    private bool _refreshingHistory;
    private bool _historyRefreshPending;

    /// <summary>When command audio recording started; commands after it must carry an audio reference.</summary>
    private DateTimeOffset? _commandAudioExpectedSince;
    private CancellationTokenSource? _replayCts;
    private bool _disposed;

    public VoiceControlViewModel(
        IVoiceSession session,
        IVoiceCommandLog? commandLog = null,
        ICommandAudioPlayer? commandAudioPlayer = null,
        IUserPreferencesAdmin? preferences = null,
        IClock? clock = null)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _commandLog = commandLog;
        _commandAudioPlayer = commandAudioPlayer;
        _preferences = preferences;
        _clock = clock ?? new SystemClock();
        if (_preferences is not null)
        {
            var current = _preferences.Current;
            _wakeChimeEnabled = current.WakeChimeEnabled;
            _selectedAsrEngine = AsrEngineOptions.FirstOrDefault(option =>
                                     string.Equals(option.Value, current.AsrEngine, StringComparison.OrdinalIgnoreCase))
                                 ?? AsrEngineOptions[0];
            _whisperModelPath = current.WhisperModelPath ?? string.Empty;
        }

        _savedAsrEngineValue = _selectedAsrEngine.Value;
        _savedWhisperModelPath = _whisperModelPath;

        ToggleCommand = new AsyncRelayCommand(ToggleAsync);
        ToggleCommandAudioCommand = new AsyncRelayCommand(ToggleCommandAudioAsync);
        ToggleWakeChimeCommand = new AsyncRelayCommand(ToggleWakeChimeAsync);
        SaveVoiceEngineCommand = new AsyncRelayCommand(SaveVoiceEngineAsync);
        RefreshHistoryCommand = new AsyncRelayCommand(RefreshHistoryAsync);
        // Replay must not serialize the whole list behind one command: a slow clip would grey out
        // every row. Each row carries its own "playing" state and a new click supersedes the old clip.
        ReplayCommand = new AsyncRelayCommand<VoiceCommandHistoryItem?>(
            ReplayAsync,
            AsyncRelayCommandOptions.AllowConcurrentExecutions);
        _session.StateChanged += OnStateChanged;
        _session.Interaction += OnInteraction;
        _session.Faulted += OnFaulted;
        _isEnabled = _session.IsActive;
        UpdateStatus(_session.State);
        RecordsCommandAudio = _session.RecordsCommandAudio;
        CommandAudioStatus = DescribeCommandAudio(RecordsCommandAudio);
        _commandAudioExpectedSince = RecordsCommandAudio ? _clock.UtcNow : null;
    }

    public ObservableCollection<VoiceCommandHistoryItem> CommandHistory { get; } = [];

    public IAsyncRelayCommand ToggleCommand { get; }

    public IAsyncRelayCommand ToggleCommandAudioCommand { get; }

    public IAsyncRelayCommand ToggleWakeChimeCommand { get; }

    public IAsyncRelayCommand SaveVoiceEngineCommand { get; }

    public IAsyncRelayCommand RefreshHistoryCommand { get; }

    public IAsyncRelayCommand<VoiceCommandHistoryItem?> ReplayCommand { get; }

    /// <summary>Raised when a saved setting only takes effect in a new process.</summary>
    public event EventHandler? RestartRequested;

    public bool HasCommandHistory => CommandHistory.Count > 0;

    /// <summary>False when the host did not wire the preference admin (headless tests).</summary>
    public bool HasVoicePreferences => _preferences is not null;

    public IReadOnlyList<VoiceEngineOption> AsrEngineOptions { get; } =
    [
        new("sherpa", "sherpa-onnx（默认，低延迟）"),
        new("whisper", "Whisper（高质量批处理）")
    ];

    public bool WakeChimeEnabled
    {
        get => _wakeChimeEnabled;
        private set => SetProperty(ref _wakeChimeEnabled, value);
    }

    public VoiceEngineOption SelectedAsrEngine
    {
        get => _selectedAsrEngine;
        set
        {
            if (SetProperty(ref _selectedAsrEngine, value))
            {
                OnPropertyChanged(nameof(IsWhisperSelected));
                OnPropertyChanged(nameof(HasUnsavedChanges));
            }
        }
    }

    /// <summary>True when the ASR engine or Whisper path differs from what is persisted.</summary>
    public bool HasUnsavedChanges =>
        !string.Equals(SelectedAsrEngine.Value, _savedAsrEngineValue, StringComparison.OrdinalIgnoreCase) ||
        !string.Equals(WhisperModelPath, _savedWhisperModelPath, StringComparison.Ordinal);

    public bool IsWhisperSelected =>
        string.Equals(SelectedAsrEngine.Value, "whisper", StringComparison.OrdinalIgnoreCase);

    public string WhisperModelPath
    {
        get => _whisperModelPath;
        set
        {
            if (SetProperty(ref _whisperModelPath, value))
            {
                OnPropertyChanged(nameof(HasUnsavedChanges));
            }
        }
    }

    public string VoiceSettingsStatusMessage
    {
        get => _voiceSettingsStatusMessage;
        private set => SetProperty(ref _voiceSettingsStatusMessage, value);
    }

    /// <summary>Explicit opt-in reflected from the session; command audio is never persisted by default.</summary>
    public bool RecordsCommandAudio
    {
        get => _recordsCommandAudio;
        private set
        {
            if (SetProperty(ref _recordsCommandAudio, value))
            {
                OnPropertyChanged(nameof(CommandAudioStatus));
            }
        }
    }

    public string CommandAudioStatus
    {
        get => _commandAudioStatus;
        private set => SetProperty(ref _commandAudioStatus, value);
    }

    public string CommandHistoryStatus
    {
        get => _commandHistoryStatus;
        private set => SetProperty(ref _commandHistoryStatus, value);
    }

    public bool IsEnabled
    {
        get => _isEnabled;
        private set
        {
            if (SetProperty(ref _isEnabled, value))
            {
                // Enabling does not change the session state (it stays Sleeping until the wake word),
                // so the label must be refreshed here to distinguish "off" from "armed".
                UpdateStatus(_lastState);
            }
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    public bool IsReplaying
    {
        get => _isReplaying;
        private set => SetProperty(ref _isReplaying, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string CapabilityText
    {
        get => _capabilityText;
        private set => SetProperty(ref _capabilityText, value);
    }

    public string LastTranscript
    {
        get => _lastTranscript;
        private set => SetProperty(ref _lastTranscript, value);
    }

    public string LastFeedback
    {
        get => _lastFeedback;
        private set => SetProperty(ref _lastFeedback, value);
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (SetProperty(ref _errorMessage, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);

    /// <summary>Restores the last persisted engine choice and Whisper path, dropping unsaved edits.</summary>
    public void DiscardChanges()
    {
        SelectedAsrEngine = AsrEngineOptions.FirstOrDefault(option =>
                             string.Equals(option.Value, _savedAsrEngineValue, StringComparison.OrdinalIgnoreCase))
                         ?? AsrEngineOptions[0];
        WhisperModelPath = _savedWhisperModelPath;
        OnPropertyChanged(nameof(HasUnsavedChanges));
        VoiceSettingsStatusMessage = "已放弃未保存的修改";
    }

    /// <summary>Loads the persisted command history; called by the shell once the window exists.</summary>
    public Task InitializeAsync() => InitializeCoreAsync();

    /// <summary>
    /// Restores the saved voice switch: the user asked for voice commands to stay on across
    /// restarts, so arming happens here instead of requiring a click every launch. A capability
    /// failure leaves the switch off with a remediation hint and keeps the saved choice untouched.
    /// </summary>
    private async Task InitializeCoreAsync()
    {
        await RefreshHistoryAsync();
        if (_preferences?.Current.VoiceEnabled != true || IsEnabled || IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await ArmAsync();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or AiAssistant.Core.Exceptions.AiAssistantDomainException)
        {
            ErrorMessage = "语音未能自动启用，请检查麦克风权限和模型资产。";
            IsEnabled = false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Arms the session and mirrors what actually happened into the switch.</summary>
    private async Task ArmAsync()
    {
        ErrorMessage = string.Empty;
        await _session.StartAsync(CancellationToken.None);
        // The session can refuse to arm (for example missing wake-word assets); the switch must
        // follow what actually happened, not the capability alone.
        IsEnabled = _session.IsActive;
        CapabilityText = _session.Capability.Summary;
        if (!IsEnabled)
        {
            ErrorMessage = _session.Capability.RemediationHint ?? "语音模型或设备不可用。";
        }
    }

    /// <summary>Persists the effective switch state; a failure keeps the session working for this run.</summary>
    private async Task PersistVoiceEnabledAsync()
    {
        if (_preferences is null)
        {
            return;
        }

        try
        {
            await _preferences.SetVoiceEnabledAsync(IsEnabled, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ErrorMessage = "语音开关已生效，但偏好保存失败，重启后需要重新开启。";
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _replayCts?.Cancel();
        _session.StateChanged -= OnStateChanged;
        _session.Interaction -= OnInteraction;
        _session.Faulted -= OnFaulted;
    }

    private async Task ToggleAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        ErrorMessage = string.Empty;
        try
        {
            if (IsEnabled)
            {
                await _session.StopAsync(CancellationToken.None);
                IsEnabled = false;
            }
            else
            {
                await ArmAsync();
            }

            // Remember the choice so the switch survives a restart instead of defaulting to off.
            await PersistVoiceEnabledAsync();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or AiAssistant.Core.Exceptions.AiAssistantDomainException)
        {
            ErrorMessage = "语音切换失败，请检查麦克风权限和模型资产。";
            // Revert the optimistic toggle so the switch reflects the real (unchanged) state.
            OnPropertyChanged(nameof(IsEnabled));
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ToggleCommandAudioAsync()
    {
        if (IsBusy)
        {
            // The checkbox already flipped itself; snap it back to the session's real opt-in.
            SyncCommandAudioState();
            return;
        }

        IsBusy = true;
        ErrorMessage = string.Empty;
        try
        {
            await _session.SetCommandAudioRecordingAsync(!RecordsCommandAudio, CancellationToken.None);
            if (_preferences is not null)
            {
                await _preferences.SetVoiceSwitchesAsync(
                    WakeChimeEnabled,
                    _session.RecordsCommandAudio,
                    CancellationToken.None);
            }
        }
        catch (InvalidOperationException)
        {
            ErrorMessage = "当前会话未接入加密媒体库，无法记录命令音频。";
        }
        catch (ArgumentException ex)
        {
            ErrorMessage = ex.Message;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ErrorMessage = "命令音频设置已生效，但偏好保存失败，请检查数据目录权限。";
        }
        catch (AiAssistant.Core.Exceptions.AiAssistantDomainException)
        {
            ErrorMessage = "命令音频设置失败，请检查存储健康状态。";
        }
        finally
        {
            // Reflect what the session actually does, not what the click tried to do: a rejected or
            // failed switch that stays visually checked makes the command history look broken
            // ("已勾选记录音频，但记录里没有音频").
            SyncCommandAudioState();
            IsBusy = false;
            // Recompute the list caption so 「已留存/未留存」 matches the new opt-in immediately.
            _ = RefreshHistoryAsync();
        }
    }

    /// <summary>
    /// Mirrors the session's real command-audio opt-in into the checkbox. The control is one-way
    /// bound and toggles itself on click, so the bound value has to be re-announced even when it did
    /// not change.
    /// </summary>
    private void SyncCommandAudioState()
    {
        RecordsCommandAudio = _session.RecordsCommandAudio;
        CommandAudioStatus = DescribeCommandAudio(RecordsCommandAudio);
        _commandAudioExpectedSince = RecordsCommandAudio
            ? _commandAudioExpectedSince ?? _clock.UtcNow
            : null;
        OnPropertyChanged(nameof(RecordsCommandAudio));
        OnPropertyChanged(nameof(CommandAudioStatus));
    }

    private async Task ToggleWakeChimeAsync()
    {
        if (_preferences is null || IsBusy)
        {
            return;
        }

        IsBusy = true;
        ErrorMessage = string.Empty;
        try
        {
            var enabled = !WakeChimeEnabled;
            await _preferences.SetVoiceSwitchesAsync(
                enabled,
                RecordsCommandAudio,
                CancellationToken.None);
            WakeChimeEnabled = _preferences.Current.WakeChimeEnabled;
            VoiceSettingsStatusMessage = enabled ? "已开启唤醒提示音" : "已关闭唤醒提示音";
        }
        catch (ArgumentException ex)
        {
            ErrorMessage = ex.Message;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ErrorMessage = "提示音设置保存失败，请检查数据目录权限。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task SaveVoiceEngineAsync()
    {
        if (_preferences is null || IsBusy)
        {
            return;
        }

        IsBusy = true;
        ErrorMessage = string.Empty;
        try
        {
            var modelPath = NormalizeWhisperPath();
            if (SelectedAsrEngine.Value == "whisper" && modelPath is not null && !File.Exists(modelPath))
            {
                ErrorMessage = "Whisper 模型文件不存在，请检查路径。";
                return;
            }

            await _preferences.SetAsrEngineAsync(
                SelectedAsrEngine.Value,
                modelPath,
                CancellationToken.None);
            _savedAsrEngineValue = SelectedAsrEngine.Value;
            _savedWhisperModelPath = WhisperModelPath;
            OnPropertyChanged(nameof(HasUnsavedChanges));
            VoiceSettingsStatusMessage = "已保存识别引擎，正在重启应用…";
            // The engine is registered at startup, so saving alone would leave the page claiming a
            // change that is not in effect. Every restart-bound setting uses the same flow.
            RestartRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (ArgumentException ex)
        {
            ErrorMessage = ex.Message;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ErrorMessage = "识别引擎设置保存失败，请检查数据目录权限。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private string? NormalizeWhisperPath() =>
        string.IsNullOrWhiteSpace(WhisperModelPath) ? null : WhisperModelPath.Trim();

    private static string DescribeCommandAudio(bool enabled) => enabled
        ? "命令音频已开启：唤醒后的命令音频会以 AES-GCM 加密保存，按「设置 → 数据与存储 → 保留与清理」中的保留期自动擦除；可在下方记录中重听。"
        : "命令音频仅驻留内存，不落盘。";

    private async Task RefreshHistoryAsync()
    {
        // Interactions arrive in bursts (wake chime, transcript, feedback). Coalesce them into one
        // in-flight query plus at most one follow-up so the newest command is never dropped.
        if (_commandLog is null || _disposed)
        {
            return;
        }

        if (_refreshingHistory)
        {
            _historyRefreshPending = true;
            return;
        }

        _refreshingHistory = true;
        try
        {
            do
            {
                _historyRefreshPending = false;
                var records = await _commandLog.ListRecentAsync(CommandHistoryLimit, CancellationToken.None);
                if (_disposed)
                {
                    return;
                }

                CommandHistory.Clear();
                foreach (var record in records)
                {
                    CommandHistory.Add(new VoiceCommandHistoryItem(record));
                }

                CommandHistoryStatus = records.Count == 0
                    ? "尚无命令记录。启用语音后说「你好时光」开始。"
                    : BuildHistoryStatus();
                OnPropertyChanged(nameof(HasCommandHistory));
            }
            while (_historyRefreshPending && !_disposed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                "Desktop.VoiceControlViewModel.RefreshHistory",
                ex);
            ErrorMessage = "读取命令记录失败，请检查加密数据库状态。";
        }
        finally
        {
            _refreshingHistory = false;
        }
    }

    private async Task ReplayAsync(VoiceCommandHistoryItem? item)
    {
        if (item is null || _disposed)
        {
            return;
        }

        if (!item.HasAudio)
        {
            ErrorMessage = item.WasAudioCleared
                ? "该命令的音频已按保留期清理，无法重听。"
                : "该命令没有留存的音频（记录未开启或已过期）。";
            return;
        }

        if (_commandAudioPlayer is null)
        {
            ErrorMessage = "当前环境不支持重听命令音频。";
            return;
        }

        // A new click supersedes the clip in flight. Combined with per-row state this guarantees a
        // slow or wedged device can never leave every replay button disabled.
        var cts = new CancellationTokenSource();
        _replayCts?.Cancel();
        _replayCts = cts;
        foreach (var entry in CommandHistory)
        {
            entry.IsPlaying = false;
        }

        item.IsPlaying = true;
        IsReplaying = true;
        ErrorMessage = string.Empty;
        try
        {
            var played = await _commandAudioPlayer.PlayAsync(item.Record.AudioContentId!, cts.Token);
            if (!ReferenceEquals(_replayCts, cts))
            {
                // A newer replay took over and owns the status line.
                return;
            }

            if (played)
            {
                CommandHistoryStatus = $"已重听 {item.TimeText} 的命令音频";
            }
            else
            {
                item.MarkAudioCleared();
                CommandHistoryStatus = "音频已过期或被擦除。";
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer replay, or the page was closed while the clip was playing.
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or AiAssistant.Core.Exceptions.AiAssistantDomainException)
        {
            if (ReferenceEquals(_replayCts, cts))
            {
                ErrorMessage = "重听失败，请检查音频设备与存储状态。";
            }
        }
        finally
        {
            item.IsPlaying = false;
            if (ReferenceEquals(_replayCts, cts))
            {
                _replayCts = null;
                IsReplaying = false;
            }

            cts.Dispose();
        }
    }

    private string BuildHistoryStatus()
    {
        var cleared = CommandHistory.Count(entry => entry.WasAudioCleared);
        var status = cleared == 0
            ? $"最近 {CommandHistory.Count} 条（新→旧）"
            : $"最近 {CommandHistory.Count} 条（新→旧）· {cleared} 条音频已清理";

        // Recording is on but a command since then carries no reference: say so instead of leaving the
        // row at 「未留存」 with no explanation (quota or an unavailable encrypted store are the causes).
        var missing = _commandAudioExpectedSince is { } since
            ? CommandHistory.Count(entry =>
                !entry.HasAudio && !entry.WasAudioCleared && entry.Record.OccurredAtUtc >= since)
            : 0;
        return missing == 0
            ? status
            : $"{status} · {missing} 条命令未留存音频（存储空间不足或加密媒体库不可用）";
    }

    private void OnStateChanged(object? sender, VoiceSessionState state) =>
        DispatchToUi(() => UpdateStatus(state));

    private void OnInteraction(object? sender, VoiceInteraction interaction) =>
        DispatchToUi(() => ApplyInteraction(interaction));

    private void OnFaulted(object? sender, VoiceSessionFault fault) =>
        DispatchToUi(() => ApplyFault(fault));

    private void DispatchToUi(Action action)
    {
        if (_disposed)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed)
                {
                    action();
                }
            });
        }
    }

    private void ApplyInteraction(VoiceInteraction interaction)
    {
        if (!string.IsNullOrWhiteSpace(interaction.Transcript))
        {
            LastTranscript = interaction.Transcript;
        }

        LastFeedback = interaction.Feedback;
        CapabilityText = _session.Capability.Summary;
        // A new command was persisted (or rejected); keep the review list in step with the session.
        _ = RefreshHistoryAsync();
    }

    private void ApplyFault(VoiceSessionFault fault)
    {
        // The pump is gone: the switch must show "off" and tell the user what to do, instead of
        // leaving the page claiming it is armed while the microphone is closed.
        IsEnabled = false;
        StatusText = "语音已停止";
        CapabilityText = _session.Capability.Summary;
        ErrorMessage = $"{fault.Reason}；请重新启用语音。";
    }

    private void UpdateStatus(VoiceSessionState state)
    {
        _lastState = state;
        StatusText = state switch
        {
            VoiceSessionState.Sleeping => IsEnabled ? "已启用 · 待唤醒" : "语音休眠",
            VoiceSessionState.Listening => "正在聆听",
            VoiceSessionState.Processing => "正在处理",
            VoiceSessionState.Responding => "正在反馈",
            _ => "语音未知状态"
        };
        // The capability summary now distinguishes "ready but disabled" from "armed", so it has to
        // follow the session state instead of being captured once in the constructor.
        CapabilityText = _session.Capability.Summary;
    }
}
