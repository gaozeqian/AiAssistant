using System.Collections.ObjectModel;
using System.Globalization;
using AiAssistant.Application.Ports;
using AiAssistant.Application.UseCases;
using AiAssistant.Core.Domain;
using AiAssistant.Core.Exceptions;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiAssistant.Desktop.ViewModels;

public sealed class CaptureControlViewModel : ObservableObject, IUnsavedChangesSource, IDisposable
{
    private readonly CaptureControlUseCase _capture;
    private readonly CaptureTransparencyUseCase? _transparency;
    private readonly IUserPreferencesAdmin? _preferences;
    private bool _isPaused;
    private bool _isBusy;
    private bool _autoStartEnabled;
    private string _blacklistText = string.Empty;
    private string _captureDirectoriesText = string.Empty;
    private int _captureIdleSeconds = 90;
    private int _captureMaxFrameSeconds = 90;
    private string _captureStatusMessage = "采集仅保存在本机加密数据库中";
    private string _captureSettingsStatusMessage = string.Empty;
    private bool _confirmBroadCaptureScope;
    private string _blacklistStatusMessage = string.Empty;
    private string _autoStartStatusMessage = string.Empty;
    private string _metricsText = string.Empty;
    private string _autoStartText = "尚未启用开机自启";
    private string _todayCaptureSummary = "正在读取今日采集…";
    private string _todaySourceText = string.Empty;
    private string _transparencyStatusMessage = string.Empty;
    private bool _isTransparencyBusy;
    private bool _sensitiveScreenshotMaskingEnabled = true;
    private string _sensitiveMaskingStatusMessage = string.Empty;
    private bool _lastCaptureSaveRequiresRestart;
    private bool _disposed;

    // 上次载入/保存时的值：用于判断"有未保存的修改"，避免切页时静默丢弃编辑内容。
    private string _savedBlacklistText = string.Empty;
    private string _savedCaptureDirectoriesText = string.Empty;
    private int _savedCaptureIdleSeconds = 90;
    private int _savedCaptureMaxFrameSeconds = 90;

    public CaptureControlViewModel(
        CaptureControlUseCase capture,
        IPrivacyChannelControl? privacyChannels = null,
        IUserPreferencesAdmin? preferences = null,
        CaptureTransparencyUseCase? transparency = null)
    {
        _capture = capture ?? throw new ArgumentNullException(nameof(capture));
        _transparency = transparency;
        _preferences = preferences;
        TogglePauseCommand = new AsyncRelayCommand(TogglePauseAsync);
        SaveBlacklistCommand = new AsyncRelayCommand(SaveBlacklistAsync);
        SaveCaptureSettingsCommand = new AsyncRelayCommand(SaveCaptureSettingsAsync);
        CaptureSnapshotCommand = new AsyncRelayCommand(CaptureSnapshotAsync);
        ToggleAutoStartCommand = new AsyncRelayCommand(ToggleAutoStartAsync);
        RefreshTransparencyCommand = new AsyncRelayCommand(RefreshTransparencyAsync, () => !IsTransparencyBusy);
        ToggleSensitiveScreenshotMaskingCommand = new AsyncRelayCommand(ToggleSensitiveScreenshotMaskingAsync);
        Channels = new PrivacyChannelViewModel(privacyChannels);
        BlacklistText = string.Join(Environment.NewLine, _capture.BlacklistedPatterns);
        ApplyCapturePreferences();
        PrivacySavedBaseline();
        _capture.MetricsUpdated += OnMetricsUpdated;
        ApplyMetrics(_capture.GetMetrics());
    }

    public event EventHandler? StateChanged;

    /// <summary>Raised when a saved change only takes effect in a new process (the file whitelist).</summary>
    public event EventHandler? RestartRequested;

    /// <summary>Opt-in evidence channels (meeting transcription, browser tab ingest) shown on the same page.</summary>
    public PrivacyChannelViewModel Channels { get; }

    public ObservableCollection<CaptureAppRow> TodayApps { get; } = [];

    public IAsyncRelayCommand RefreshTransparencyCommand { get; }

    public string TodayCaptureSummary
    {
        get => _todayCaptureSummary;
        private set => SetProperty(ref _todayCaptureSummary, value);
    }

    public string TodaySourceText
    {
        get => _todaySourceText;
        private set => SetProperty(ref _todaySourceText, value);
    }

    public string TransparencyStatusMessage
    {
        get => _transparencyStatusMessage;
        private set
        {
            if (SetProperty(ref _transparencyStatusMessage, value))
            {
                OnPropertyChanged(nameof(HasTransparencyStatus));
            }
        }
    }

    public bool HasTransparencyStatus => !string.IsNullOrEmpty(TransparencyStatusMessage);

    public bool IsTransparencyBusy
    {
        get => _isTransparencyBusy;
        private set
        {
            if (SetProperty(ref _isTransparencyBusy, value))
            {
                RefreshTransparencyCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public IAsyncRelayCommand TogglePauseCommand { get; }

    public IAsyncRelayCommand SaveBlacklistCommand { get; }

    public IAsyncRelayCommand SaveCaptureSettingsCommand { get; }

    public IAsyncRelayCommand CaptureSnapshotCommand { get; }

    public IAsyncRelayCommand ToggleAutoStartCommand { get; }

    public bool IsPaused
    {
        get => _isPaused;
        private set
        {
            if (SetProperty(ref _isPaused, value))
            {
                OnPropertyChanged(nameof(PauseButtonText));
                OnPropertyChanged(nameof(CaptureStateText));
                StateChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public string PauseButtonText => IsPaused ? "恢复采集" : "暂停采集";

    public string CaptureStateText => IsPaused ? "已暂停 · 不补采暂停期间内容" : "正在本机采集";

    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    public bool AutoStartEnabled
    {
        get => _autoStartEnabled;
        private set
        {
            if (SetProperty(ref _autoStartEnabled, value))
            {
                AutoStartText = value ? "已启用当前用户开机自启" : "尚未启用开机自启";
            }
        }
    }

    public string BlacklistText
    {
        get => _blacklistText;
        set
        {
            if (SetProperty(ref _blacklistText, value))
            {
                OnPropertyChanged(nameof(HasPrivacyChanges));
                OnPropertyChanged(nameof(HasUnsavedChanges));
            }
        }
    }

    /// <summary>True when the blacklist draft differs from what is persisted.</summary>
    public bool HasPrivacyChanges =>
        !string.Equals(BlacklistText, _savedBlacklistText, StringComparison.Ordinal);

    /// <summary>True when the file-capture scope or cadence draft differs from what is persisted.</summary>
    public bool HasCapturePageChanges =>
        !string.Equals(CaptureDirectoriesText, _savedCaptureDirectoriesText, StringComparison.Ordinal) ||
        CaptureIdleSeconds != _savedCaptureIdleSeconds ||
        CaptureMaxFrameSeconds != _savedCaptureMaxFrameSeconds;

    /// <summary>
    /// True when either the privacy page or the capture page has edits. The shell uses it to warn
    /// before a quit would drop them; the settings window tracks the two pages separately.
    /// </summary>
    public bool HasUnsavedChanges => HasPrivacyChanges || HasCapturePageChanges;

    /// <summary>Set by the last file-capture save; only a changed whitelist needs a restart.</summary>
    public bool LastCaptureSaveRequiresRestart
    {
        get => _lastCaptureSaveRequiresRestart;
        private set => SetProperty(ref _lastCaptureSaveRequiresRestart, value);
    }

    /// <summary>False when the host did not wire the preference admin (headless tests).</summary>
    public bool HasCapturePreferences => _preferences is not null;

    public IAsyncRelayCommand ToggleSensitiveScreenshotMaskingCommand { get; }

    public bool SensitiveScreenshotMaskingEnabled
    {
        get => _sensitiveScreenshotMaskingEnabled;
        private set => SetProperty(ref _sensitiveScreenshotMaskingEnabled, value);
    }

    public string SensitiveMaskingStatusMessage
    {
        get => _sensitiveMaskingStatusMessage;
        private set
        {
            if (SetProperty(ref _sensitiveMaskingStatusMessage, value))
            {
                OnPropertyChanged(nameof(HasSensitiveMaskingStatus));
            }
        }
    }

    public bool HasSensitiveMaskingStatus => !string.IsNullOrEmpty(SensitiveMaskingStatusMessage);

    /// <summary>One directory per line; empty means file activity stays off.</summary>
    public string CaptureDirectoriesText
    {
        get => _captureDirectoriesText;
        set
        {
            if (!SetProperty(ref _captureDirectoriesText, value))
            {
                return;
            }

            // Editing the list invalidates an earlier acknowledgement: a broad scope must be
            // re-confirmed every time the text changes.
            ConfirmBroadCaptureScope = false;
            OnPropertyChanged(nameof(ConfiguredDirectoryCount));
            OnPropertyChanged(nameof(CaptureScopeSummary));
            OnPropertyChanged(nameof(BroadCaptureScopeWarning));
            OnPropertyChanged(nameof(HasBroadCaptureScope));
            OnPropertyChanged(nameof(CanSaveCaptureSettings));
            OnPropertyChanged(nameof(HasCapturePageChanges));
            OnPropertyChanged(nameof(HasUnsavedChanges));
        }
    }

    /// <summary>Number of configured capture directories, echoed next to the input.</summary>
    public int ConfiguredDirectoryCount => ParseCaptureDirectories().Length;

    public string CaptureScopeSummary => ConfiguredDirectoryCount == 0
        ? "未配置目录：不会采集文件活动。"
        : $"已配置 {ConfiguredDirectoryCount} 个目录。";

    /// <summary>
    /// Non-empty when a listed directory is a drive root or an ancestor of the user profile: those
    /// turn 「file capture」 into whole-disk collection, so the save needs an explicit acknowledgement.
    /// </summary>
    public string BroadCaptureScopeWarning
    {
        get
        {
            var broad = ParseCaptureDirectories().Where(IsBroadCaptureScope).ToArray();
            return broad.Length == 0
                ? string.Empty
                : $"以下目录覆盖整盘或用户主目录：{string.Join('、', broad)}。保存后这些位置的全部文本文件都会进入采集范围。";
        }
    }

    public bool HasBroadCaptureScope => BroadCaptureScopeWarning.Length > 0;

    public bool ConfirmBroadCaptureScope
    {
        get => _confirmBroadCaptureScope;
        set
        {
            if (SetProperty(ref _confirmBroadCaptureScope, value))
            {
                OnPropertyChanged(nameof(CanSaveCaptureSettings));
            }
        }
    }

    public bool CanSaveCaptureSettings => !HasBroadCaptureScope || ConfirmBroadCaptureScope;

    public int CaptureIdleSeconds
    {
        get => _captureIdleSeconds;
        set
        {
            if (SetProperty(ref _captureIdleSeconds, value))
            {
                OnPropertyChanged(nameof(HasCapturePageChanges));
                OnPropertyChanged(nameof(HasUnsavedChanges));
            }
        }
    }

    public int CaptureMaxFrameSeconds
    {
        get => _captureMaxFrameSeconds;
        set
        {
            if (SetProperty(ref _captureMaxFrameSeconds, value))
            {
                OnPropertyChanged(nameof(HasCapturePageChanges));
                OnPropertyChanged(nameof(HasUnsavedChanges));
            }
        }
    }

    public string CaptureSettingsStatusMessage
    {
        get => _captureSettingsStatusMessage;
        private set => SetProperty(ref _captureSettingsStatusMessage, value);
    }

    public string CaptureStatusMessage
    {
        get => _captureStatusMessage;
        private set => SetProperty(ref _captureStatusMessage, value);
    }

    public string BlacklistStatusMessage
    {
        get => _blacklistStatusMessage;
        private set => SetProperty(ref _blacklistStatusMessage, value);
    }

    public string AutoStartStatusMessage
    {
        get => _autoStartStatusMessage;
        private set => SetProperty(ref _autoStartStatusMessage, value);
    }

    public string MetricsText
    {
        get => _metricsText;
        private set => SetProperty(ref _metricsText, value);
    }

    public string AutoStartText
    {
        get => _autoStartText;
        private set => SetProperty(ref _autoStartText, value);
    }

    public async Task InitializeAsync()
    {
        ApplyCapturePreferences();
        AutoStartEnabled = await _capture.IsAutoStartEnabledAsync();
        ApplyMetrics(_capture.GetMetrics());
        Channels.Refresh();
        await RefreshTransparencyAsync();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _capture.MetricsUpdated -= OnMetricsUpdated;
    }

    private async Task TogglePauseAsync()
    {
        await RunSafelyAsync(async () =>
        {
            await _capture.TogglePauseAsync();
            ApplyMetrics(_capture.GetMetrics());
            CaptureStatusMessage = IsPaused ? "已暂停，恢复后不会补采此期间的数据" : "已恢复本机采集";
        }, message => CaptureStatusMessage = message);
    }

    private async Task RefreshTransparencyAsync()
    {
        if (_transparency is null)
        {
            TodayCaptureSummary = "当前环境没有接入采集透明度查询。";
            TodaySourceText = string.Empty;
            TodayApps.Clear();
            return;
        }

        if (IsTransparencyBusy)
        {
            return;
        }

        IsTransparencyBusy = true;
        try
        {
            var snapshot = await _transparency.GetTodayAsync(CancellationToken.None);
            TodayCaptureSummary = snapshot.Day.EventCount == 0
                ? "今天还没有采集到活动。开始使用后，这里会显示应用与来源计数。"
                : $"今天已采集 {snapshot.Day.EventCount} 条活动 · {snapshot.Day.MediaCount} 张截图" +
                  (snapshot.LastCaptureAtUtc is { } last
                      ? $" · 最后 {last.ToLocalTime():HH:mm}"
                      : string.Empty);
            TodaySourceText = string.Join(
                " · ",
                snapshot.Day.Sources.Select(item => $"{SourceLabel(item.Source)} {item.EventCount}"));

            TodayApps.Clear();
            foreach (var app in snapshot.Day.Apps)
            {
                var isPaused = snapshot.SessionPausedApps.Contains(app.AppName, StringComparer.OrdinalIgnoreCase);
                TodayApps.Add(new CaptureAppRow(
                    app.AppName,
                    app.EventCount,
                    app.MediaCount,
                    app.LastOccurredAtUtc,
                    isPaused,
                    () => PauseOrResumeAsync(app.AppName, isPaused),
                    () => ExcludeAppAsync(app.AppName)));
            }

            TransparencyStatusMessage = snapshot.SessionPausedApps.Count == 0
                ? string.Empty
                : $"本次运行已暂停：{string.Join("、", snapshot.SessionPausedApps)}";
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Core.Exceptions.AiAssistantDomainException)
        {
            TransparencyStatusMessage = "读取今日采集失败；采集本身不受影响。";
        }
        finally
        {
            IsTransparencyBusy = false;
        }
    }

    private async Task PauseOrResumeAsync(string appName, bool isPaused)
    {
        if (_transparency is null)
        {
            return;
        }

        try
        {
            if (isPaused)
            {
                await _transparency.ResumeAppAsync(appName, CancellationToken.None);
            }
            else
            {
                await _transparency.PauseAppAsync(appName, CancellationToken.None);
            }

            await RefreshTransparencyAsync();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Core.Exceptions.AiAssistantDomainException)
        {
            TransparencyStatusMessage = "暂停状态未保存；采集本身不受影响。";
        }
    }

    private async Task ExcludeAppAsync(string appName)
    {
        if (_transparency is null)
        {
            return;
        }

        try
        {
            await _transparency.ExcludeAppAsync(appName, CancellationToken.None);
            BlacklistText = string.Join(Environment.NewLine, _capture.BlacklistedPatterns);
            PrivacySavedBaseline();
            await RefreshTransparencyAsync();
            TransparencyStatusMessage = $"已永久排除「{appName}」；重启后仍生效。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Core.Exceptions.AiAssistantDomainException)
        {
            TransparencyStatusMessage = "排除未保存；请检查本地存储权限。";
        }
    }

    private static string SourceLabel(SourceKind source) => source switch
    {
        SourceKind.WindowActivity => "窗口",
        SourceKind.ScreenFrame => "截图",
        SourceKind.FileActivity => "文件",
        SourceKind.MicrophoneAudio => "音频",
        SourceKind.BrowserTab => "浏览器",
        SourceKind.SystemControl => "控制",
        _ => "其他"
    };

    private async Task SaveBlacklistAsync()
    {
        await RunSafelyAsync(async () =>
        {
            var patterns = BlacklistText.Split(['\r', '\n', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (_preferences is not null)
            {
                await _preferences.SetCaptureBlacklistAsync(patterns, CancellationToken.None);
            }

            await _capture.UpdateBlacklistAsync(patterns);
            BlacklistText = string.Join(Environment.NewLine, _capture.BlacklistedPatterns);
            PrivacySavedBaseline();
            BlacklistStatusMessage = "黑名单已生效并保存；匹配的应用或窗口不会写入事件";
        }, message => BlacklistStatusMessage = message);
    }

    private async Task SaveCaptureSettingsAsync()
    {
        if (_preferences is null || IsBusy)
        {
            return;
        }

        if (HasBroadCaptureScope && !ConfirmBroadCaptureScope)
        {
            CaptureSettingsStatusMessage = "该目录会覆盖整盘或用户主目录，请先勾选“我确认采集范围”再保存。";
            return;
        }

        IsBusy = true;
        LastCaptureSaveRequiresRestart = false;
        try
        {
            var directories = ParseCaptureDirectories();
            // The whitelist is captured when the sources start, so only a real change needs a restart;
            // a cadence-only save takes effect immediately and must not relaunch the app.
            var whitelistChanged = !directories.SequenceEqual(
                _preferences.Current.CaptureDirectories,
                StringComparer.OrdinalIgnoreCase);
            LastCaptureSaveRequiresRestart = whitelistChanged;
            await _preferences.SetCaptureAsync(
                directories,
                CaptureIdleSeconds,
                CaptureMaxFrameSeconds,
                CancellationToken.None);
            ApplyCapturePreferences();
            CaptureSettingsStatusMessage = whitelistChanged
                ? $"已保存 {ConfiguredDirectoryCount} 个目录：采集节奏立即生效；文件白名单需要重启应用后生效。"
                : $"已保存 {ConfiguredDirectoryCount} 个目录：采集节奏立即生效。";
            if (whitelistChanged)
            {
                RestartRequested?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (ArgumentException ex)
        {
            CaptureSettingsStatusMessage = ex.Message;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            CaptureSettingsStatusMessage = "保存失败，请检查数据目录权限。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private string[] ParseCaptureDirectories() => CaptureDirectoriesText.Split(
        ['\r', '\n', ';'],
        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// A filesystem root, the user profile itself, or any ancestor of it — the directories that
    /// silently turn 「file activity」 into whole-disk collection.
    /// </summary>
    private static bool IsBroadCaptureScope(string directory)
    {
        try
        {
            var full = Path.GetFullPath(directory);
            var root = Path.GetPathRoot(full);
            if (!string.IsNullOrWhiteSpace(root) &&
                string.Equals(
                    full.TrimEnd(Path.DirectorySeparatorChar),
                    root.TrimEnd(Path.DirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(profile))
            {
                return false;
            }

            var normalizedProfile = Path.GetFullPath(profile).TrimEnd(Path.DirectorySeparatorChar);
            var normalizedDirectory = full.TrimEnd(Path.DirectorySeparatorChar);
            return normalizedProfile.Equals(normalizedDirectory, StringComparison.OrdinalIgnoreCase) ||
                   normalizedProfile.StartsWith(
                       normalizedDirectory + Path.DirectorySeparatorChar,
                       StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            // Invalid paths are reported by the save call; this check only classifies scope.
            return false;
        }
    }

    private void ApplyCapturePreferences()
    {
        if (_preferences is null)
        {
            return;
        }

        var current = _preferences.Current;
        CaptureDirectoriesText = string.Join(Environment.NewLine, current.CaptureDirectories);
        CaptureIdleSeconds = current.CaptureIdleSeconds;
        CaptureMaxFrameSeconds = current.CaptureMaxFrameSeconds;
        SensitiveScreenshotMaskingEnabled = current.SensitiveScreenshotMasking;
        CapturePageSavedBaseline();
    }

    /// <summary>Restores the last persisted blacklist and capture settings, dropping unsaved edits.</summary>
    public void DiscardChanges()
    {
        DiscardPrivacyChanges();
        DiscardCapturePageChanges();
    }

    /// <summary>Drops the blacklist draft; used by the privacy category's discard prompt.</summary>
    public void DiscardPrivacyChanges()
    {
        BlacklistText = string.Join(Environment.NewLine, _capture.BlacklistedPatterns);
        PrivacySavedBaseline();
        BlacklistStatusMessage = "已放弃未保存的修改";
    }

    /// <summary>Drops the file-capture scope and cadence drafts; used by the capture category's discard prompt.</summary>
    public void DiscardCapturePageChanges()
    {
        if (_preferences is not null)
        {
            ApplyCapturePreferences();
        }
        else
        {
            CaptureDirectoriesText = _savedCaptureDirectoriesText;
            CaptureIdleSeconds = _savedCaptureIdleSeconds;
            CaptureMaxFrameSeconds = _savedCaptureMaxFrameSeconds;
            CapturePageSavedBaseline();
        }

        CaptureSettingsStatusMessage = "已放弃未保存的修改";
    }

    /// <summary>Marks the file-capture fields as persisted, clearing <see cref="HasCapturePageChanges"/>.</summary>
    private void CapturePageSavedBaseline()
    {
        _savedCaptureDirectoriesText = CaptureDirectoriesText;
        _savedCaptureIdleSeconds = CaptureIdleSeconds;
        _savedCaptureMaxFrameSeconds = CaptureMaxFrameSeconds;
        OnPropertyChanged(nameof(HasCapturePageChanges));
        OnPropertyChanged(nameof(HasUnsavedChanges));
    }

    /// <summary>Marks the blacklist as persisted, clearing <see cref="HasPrivacyChanges"/>.</summary>
    private void PrivacySavedBaseline()
    {
        _savedBlacklistText = BlacklistText;
        OnPropertyChanged(nameof(HasPrivacyChanges));
        OnPropertyChanged(nameof(HasUnsavedChanges));
    }

    private async Task CaptureSnapshotAsync()
    {
        await RunSafelyAsync(async () =>
        {
            // Keep the user informed while a platform permission dialog (macOS TCC, Wayland
            // portal) is pending: the command can legitimately wait tens of seconds for them.
            if (!IsPaused)
            {
                CaptureStatusMessage = "正在采集快照…若系统弹出屏幕共享授权，请允许。";
            }

            await _capture.CaptureSnapshotNowAsync();
            CaptureStatusMessage = IsPaused ? "当前已暂停，未生成快照" : "快照已提交，返回时间线刷新即可查看";
        }, message => CaptureStatusMessage = message);
    }

    private async Task ToggleSensitiveScreenshotMaskingAsync()
    {
        if (_preferences is null || IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var enabled = !SensitiveScreenshotMaskingEnabled;
            await _preferences.SetSensitiveScreenshotMaskingAsync(enabled, CancellationToken.None);
            SensitiveScreenshotMaskingEnabled = _preferences.Current.SensitiveScreenshotMasking;
            SensitiveMaskingStatusMessage = SensitiveScreenshotMaskingEnabled
                ? "已开启：截图落盘前遮罩敏感区域；无法定位敏感区域时不保存该截图。"
                : "已关闭：截图原样加密保存；事件文字仍会脱敏。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or AiAssistantDomainException)
        {
            SensitiveScreenshotMaskingEnabled = _preferences.Current.SensitiveScreenshotMasking;
            SensitiveMaskingStatusMessage = "保存失败，请检查数据目录权限。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ToggleAutoStartAsync()
    {
        if (_disposed || IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var enabled = !AutoStartEnabled;
            await _capture.SetAutoStartEnabledAsync(enabled);
            AutoStartEnabled = await _capture.IsAutoStartEnabledAsync();
            AutoStartStatusMessage = AutoStartEnabled == enabled ? "开机自启设置已更新" : "平台未应用该设置，请查看能力诊断";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or AiAssistantDomainException)
        {
            // Revert the optimistic toggle so the switch reflects the real (unchanged) state.
            AutoStartEnabled = await _capture.IsAutoStartEnabledAsync();
            AutoStartStatusMessage = "操作未完成，请检查平台权限、剩余磁盘空间或查看诊断页";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunSafelyAsync(Func<Task> action, Action<string> onError)
    {
        if (_disposed || IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await action();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or AiAssistantDomainException)
        {
            onError("操作未完成，请检查平台权限、剩余磁盘空间或查看诊断页");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void OnMetricsUpdated(object? sender, CapturePipelineMetrics metrics)
    {
        if (_disposed)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyMetrics(metrics);
        }
        else
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed)
                {
                    ApplyMetrics(metrics);
                }
            });
        }
    }

    private void ApplyMetrics(CapturePipelineMetrics metrics)
    {
        IsPaused = metrics.IsPaused;
        MetricsText = $"队列 {metrics.QueuedDataItems} · 已保存 {metrics.PersistedEvents} · 合并重复 {metrics.CoalescedDuplicateFrames} · 黑名单拦截 {metrics.DroppedByBlacklist} · 会话暂停 {metrics.DroppedBySessionPause} · 过载丢弃 {metrics.DroppedByOverload}";
    }
}

/// <summary>One application row in the today's-capture transparency panel.</summary>
public sealed class CaptureAppRow
{
    public CaptureAppRow(
        string appName,
        int eventCount,
        int mediaCount,
        DateTimeOffset? lastOccurredAtUtc,
        bool isPaused,
        Func<Task> togglePause,
        Func<Task> exclude)
    {
        AppName = appName;
        EventCount = eventCount;
        MediaCount = mediaCount;
        IsPaused = isPaused;
        LastSeenText = lastOccurredAtUtc is { } last
            ? last.ToLocalTime().ToString("HH:mm", CultureInfo.CurrentCulture)
            : "—";
        TogglePauseCommand = new AsyncRelayCommand(togglePause);
        ExcludeCommand = new AsyncRelayCommand(exclude);
    }

    public string AppName { get; }

    public int EventCount { get; }

    public int MediaCount { get; }

    public bool IsPaused { get; }

    public string CountText => $"{EventCount} 条 · {MediaCount} 张截图";

    public string LastSeenText { get; }

    public string PauseButtonText => IsPaused ? "恢复" : "暂停";

    public IAsyncRelayCommand TogglePauseCommand { get; }

    public IAsyncRelayCommand ExcludeCommand { get; }
}
