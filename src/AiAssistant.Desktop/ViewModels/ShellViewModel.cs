using System.ComponentModel;
using System.Globalization;
using AiAssistant.Application.Ports;
using Avalonia;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiAssistant.Desktop.ViewModels;

public sealed class ShellViewModel : ObservableObject, IDisposable
{
    private readonly IUserPreferencesAdmin? _preferences;
    // 必须写全 Avalonia.Application：本文件同时 using AiAssistant.Application.Ports，短名会被解析成那个命名空间。
    private readonly IPlatformSettings? _platformSettings = Avalonia.Application.Current?.PlatformSettings;
    private int _selectedSectionIndex;
    private string _captureStatus = "本机加密存储";
    private readonly VoiceNavigationHub? _voiceNavigation;
    private bool _exitArmed;
    private bool _trayNoticeVisible;
    private bool _isShortcutHelpVisible;
    private bool _isOnboardingVisible;
    private bool _suppressSectionGuard;
    private string _sectionSwitchWarning = string.Empty;
    private int _pendingSectionIndex = -1;
    private CancellationTokenSource? _sectionArmCts;
    private CancellationTokenSource? _exitArmCts;

    public ShellViewModel(
        TimelineViewModel timeline,
        CaptureControlViewModel capture,
        DiagnosticsViewModel diagnostics,
        ReportsViewModel reports,
        VoiceControlViewModel? voice = null,
        VoiceNavigationHub? voiceNavigation = null,
        SearchViewModel? search = null,
        DataManagementViewModel? data = null,
        IUserPreferencesAdmin? preferences = null,
        OnboardingViewModel? onboarding = null,
        MeetingsViewModel? meetings = null,
        SettingsViewModel? settings = null)
    {
        _preferences = preferences;
        Onboarding = onboarding;
        Settings = settings ?? new SettingsViewModel();
        Timeline = timeline ?? throw new ArgumentNullException(nameof(timeline));
        Capture = capture ?? throw new ArgumentNullException(nameof(capture));
        Diagnostics = diagnostics ?? throw new ArgumentNullException(nameof(diagnostics));
        Reports = reports ?? throw new ArgumentNullException(nameof(reports));
        Voice = voice;
        Search = search;
        Data = data;
        Meetings = meetings;
        _voiceNavigation = voiceNavigation;
        // 窗口级快捷键与深链按钮在覆盖整个窗口的层打开时不可用：Ctrl+数字 / Ctrl+F / F5 不应作用于
        // 遮罩背后的页面，首启向导期间也不应再叠一层快捷键帮助。F1 与 Esc 仍用于关闭已打开的帮助。
        SelectSectionCommand = new RelayCommand<string>(SelectSection, _ => !IsWindowModalOpen);
        ShowSearchCommand = new RelayCommand(ShowSearch, () => !IsWindowModalOpen);
        RefreshCurrentCommand = new AsyncRelayCommand(RefreshCurrentAsync, () => !IsWindowModalOpen);
        ToggleThemeCommand = new RelayCommand(ToggleTheme);
        RequestExitCommand = new RelayCommand(RequestExit);
        DismissTrayNoticeCommand = new RelayCommand(DismissTrayNotice);
        OpenOnboardingCommand = new AsyncRelayCommand(OpenOnboardingAsync, () => Onboarding is not null);
        ToggleShortcutHelpCommand = new RelayCommand(
            () => IsShortcutHelpVisible = !IsShortcutHelpVisible,
            () => !IsOnboardingVisible);
        CloseShortcutHelpCommand = new RelayCommand(() => IsShortcutHelpVisible = false);
        // 全新安装没有 preferences.json：先显示窗口并说明"关闭＝隐藏到托盘"，
        // 用户确认过一次后才回到托盘常驻启动，避免首次运行看起来"什么都没发生"。
        _trayNoticeVisible = IsFirstRun;

        if (_platformSettings is not null)
        {
            _platformSettings.ColorValuesChanged += OnPlatformColorValuesChanged;
        }
        Capture.StateChanged += OnCaptureStateChanged;
        Capture.RestartRequested += OnRestartBoundSettingSaved;
        Reports.ReportJobsChanged += OnReportJobsChanged;
        Reports.InsightNavigationRequested += OnInsightNavigationRequested;
        Reports.EvidenceNavigationRequested += OnEvidenceNavigationRequested;
        Timeline.ReportRefreshRequested += OnTimelineReportRefreshRequested;
        if (Onboarding is not null)
        {
            Onboarding.CloseRequested += OnOnboardingClosed;
            Onboarding.StateChanged += OnOnboardingStateChanged;
            Onboarding.RestartRequested += OnOnboardingRestartRequested;
            _isOnboardingVisible = Onboarding.ShouldShow;
        }

        Settings.OnboardingRequested += OnOnboardingRequested;
        CaptureStatus = Capture.CaptureStateText;
        if (_voiceNavigation is not null)
        {
            _voiceNavigation.TimelineRequested += OnTimelineRequested;
            _voiceNavigation.ReportsRequested += OnReportsRequested;
            _voiceNavigation.ExitRequested += OnExitRequested;
        }

        if (Search is not null)
        {
            Search.NavigationRequested += OnEvidenceNavigationRequested;
        }

        if (Meetings is not null)
        {
            Meetings.EvidenceNavigationRequested += OnEvidenceNavigationRequested;
        }

        Settings.ModelConfig.RestartRequested += OnRestartRequested;
        Settings.ModelConfig.PropertyChanged += OnModelConfigPropertyChanged;
        Diagnostics.PropertyChanged += OnDiagnosticsPropertyChanged;
        Diagnostics.VoicePageRequested += OnVoicePageRequested;
        // Both restart-bound settings (voice engine, local MCP port) use the same flow as the model
        // configuration: save, then relaunch so the change is actually in effect.
        Settings.RestartRequested += OnRestartBoundSettingSaved;
        if (Voice is not null)
        {
            Voice.RestartRequested += OnRestartBoundSettingSaved;
        }

        if (Data is not null)
        {
            Data.RestartRequested += OnDataRestartRequested;
        }
    }

    public TimelineViewModel Timeline { get; }

    public CaptureControlViewModel Capture { get; }

    public DiagnosticsViewModel Diagnostics { get; }

    /// <summary>
    /// Model endpoints, consent and the local MCP listener. Separate from <see cref="Diagnostics"/>:
    /// settings are what the user configures, diagnostics answer whether something is broken.
    /// </summary>
    public SettingsViewModel Settings { get; }

    public ReportsViewModel Reports { get; }

    public VoiceControlViewModel? Voice { get; }

    public SearchViewModel? Search { get; }

    public DataManagementViewModel? Data { get; }

    public MeetingsViewModel? Meetings { get; }

    public OnboardingViewModel? Onboarding { get; }

    public bool HasOnboarding => Onboarding is not null;

    public bool IsOnboardingVisible
    {
        get => _isOnboardingVisible;
        private set
        {
            if (SetProperty(ref _isOnboardingVisible, value))
            {
                OnPropertyChanged(nameof(ShowOnboardingHint));
                OnPropertyChanged(nameof(IsWindowModalOpen));
                NotifyShortcutCommands();
            }
        }
    }

    /// <summary>
    /// True while a layer that covers the whole window (shortcut help, first-run wizard) is open.
    /// The pages underneath must not react to window shortcuts until it closes.
    /// </summary>
    public bool IsWindowModalOpen => IsShortcutHelpVisible || IsOnboardingVisible;

    /// <summary>Shown after Skip: the wizard is closed but the first-run setup is still incomplete.</summary>
    public bool ShowOnboardingHint =>
        Onboarding is not null &&
        !IsOnboardingVisible &&
        Onboarding.State != OnboardingState.Done;

    public IAsyncRelayCommand OpenOnboardingCommand { get; }

    public IRelayCommand<string> SelectSectionCommand { get; }

    public IRelayCommand ShowSearchCommand { get; }

    public IAsyncRelayCommand RefreshCurrentCommand { get; }

    public IRelayCommand ToggleThemeCommand { get; }

    public IRelayCommand RequestExitCommand { get; }

    /// <summary>Dismisses the first-run "closing hides to tray" notice and remembers the choice.</summary>
    public IRelayCommand DismissTrayNoticeCommand { get; }

    /// <summary>F1 opens the shortcut sheet; the same key closes it again.</summary>
    public IRelayCommand ToggleShortcutHelpCommand { get; }

    /// <summary>Esc (and the sheet's own button) closes the shortcut sheet.</summary>
    public IRelayCommand CloseShortcutHelpCommand { get; }

    /// <summary>Raised when Ctrl+F should move the keyboard focus into the search box.</summary>
    public event EventHandler? SearchFocusRequested;

    public bool IsShortcutHelpVisible
    {
        get => _isShortcutHelpVisible;
        private set
        {
            if (SetProperty(ref _isShortcutHelpVisible, value))
            {
                OnPropertyChanged(nameof(IsWindowModalOpen));
                NotifyShortcutCommands();
            }
        }
    }

    /// <summary>Commands whose availability depends on <see cref="IsWindowModalOpen"/> re-evaluate here.</summary>
    private void NotifyShortcutCommands()
    {
        SelectSectionCommand.NotifyCanExecuteChanged();
        ShowSearchCommand.NotifyCanExecuteChanged();
        RefreshCurrentCommand.NotifyCanExecuteChanged();
        ToggleShortcutHelpCommand.NotifyCanExecuteChanged();
    }

    public event EventHandler? ExitRequested;

    public event Action? RestartRequested;

    /// <summary>Lets the host report a failed automatic relaunch without closing the current window.</summary>
    public void ReportRestartFailure(string message) =>
        Settings.ModelConfig.ReportRestartFailure(message);

    public event Action<ThemeVariant>? ThemeVariantChanged;

    /// <summary>Current UI theme variant; the shell applies it to the application on change.</summary>
    private ThemeVariant _themeVariant = ThemeVariant.Light;
    public ThemeVariant ThemeVariant
    {
        get => _themeVariant;
        set
        {
            if (SetProperty(ref _themeVariant, value))
            {
                OnPropertyChanged(nameof(ThemeToggleText));
                ThemeVariantChanged?.Invoke(value);
            }
        }
    }

    /// <summary>
    /// Saved theme choice, with the environment variable as the first-launch seed. Null means the
    /// user has not chosen and no variable was set, so the shell follows the operating system.
    /// </summary>
    public string? ThemePreference => _preferences?.Current.Theme;

    /// <summary>The mode this button switches TO (not the current mode).</summary>
    public string ThemeToggleText => ThemeVariant == ThemeVariant.Dark ? "浅色模式" : "深色模式";

    /// <summary>Product version in the header so users and support can identify the build.</summary>
    public string VersionText { get; } = AppVersion.Display;

    private void ToggleTheme()
    {
        ThemeVariant = ThemeVariant == ThemeVariant.Dark ? ThemeVariant.Light : ThemeVariant.Dark;
        PersistTheme(ThemeVariant);
    }

    private void PersistTheme(ThemeVariant variant)
    {
        if (_preferences is null)
        {
            return;
        }

        _ = PersistThemeAsync(variant == ThemeVariant.Dark ? "dark" : "light");
    }

    private async Task PersistThemeAsync(string theme)
    {
        try
        {
            await _preferences!.SetThemeAsync(theme, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // A theme that cannot be saved still applies for this session; the next start falls back.
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                "Desktop.ShellViewModel.PersistThemeAsync",
                ex);
        }
    }

    public int SelectedSectionIndex
    {
        get => _selectedSectionIndex;
        set
        {
            if (value == _selectedSectionIndex)
            {
                return;
            }

            // 离开一个"显式保存"的页面时先拦一次：整段白名单、保留期或模型表单不该被一次切页静默丢弃。
            // 与「退出」按钮同一种语义——同一个目标再切一次才真正放弃。
            // 程序化跳转（语音命令、"定位到时间线"、按钮深链）不走这道闸：用户已经用另一种方式
            // 表达了意图，再拦一次只会让"说打开日报却没反应"。
            if (!_suppressSectionGuard &&
                UnsavedSourceFor(_selectedSectionIndex)?.HasUnsavedChanges is true &&
                _pendingSectionIndex != value)
            {
                // 拦截后控件与视图模型会对不上，由 MainWindow 负责把标签栏拉回当前页。
                ArmSectionSwitch(value);
                return;
            }

            CancelSectionSwitch();
            SetProperty(ref _selectedSectionIndex, value);
        }
    }

    /// <summary>Shown above the tab strip when leaving a page would drop unsaved edits.</summary>
    public string SectionSwitchWarning
    {
        get => _sectionSwitchWarning;
        private set
        {
            if (SetProperty(ref _sectionSwitchWarning, value))
            {
                OnPropertyChanged(nameof(IsSectionSwitchWarningVisible));
            }
        }
    }

    public bool IsSectionSwitchWarningVisible => _sectionSwitchWarning.Length > 0;

    private static readonly string[] SectionNames =
        ["时间线", "检索与问答", "日报/周报", "隐私与控制", "语音", "数据与导出", "设置", "本地诊断", "会议"];

    private IUnsavedChangesSource? UnsavedSourceFor(int section) => section switch
    {
        ShellSection.Capture => Capture,
        ShellSection.Voice => Voice,
        ShellSection.Data => Data,
        ShellSection.Settings => Settings,
        _ => null
    };

    private void ArmSectionSwitch(int target)
    {
        _pendingSectionIndex = target;
        SectionSwitchWarning =
            $"「{SectionNames[_selectedSectionIndex]}」有未保存的修改。请先保存；若确定放弃，再切换一次即可丢弃这些修改。";

        _sectionArmCts?.Cancel();
        _sectionArmCts?.Dispose();
        _sectionArmCts = new CancellationTokenSource();
        _ = ResetSectionArmAsync(_sectionArmCts.Token);
    }

    private async Task ResetSectionArmAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!ct.IsCancellationRequested)
        {
            Dispatcher.UIThread.Post(CancelSectionSwitch);
        }
    }

    private void CancelSectionSwitch()
    {
        _pendingSectionIndex = -1;
        _sectionArmCts?.Cancel();
        _sectionArmCts?.Dispose();
        _sectionArmCts = null;
        SectionSwitchWarning = string.Empty;
    }

    public string CaptureStatus
    {
        get => _captureStatus;
        private set => SetProperty(ref _captureStatus, value);
    }

    /// <summary>
    /// Always-visible data-boundary badge: paused, local-only, intranet, or public with or without
    /// this session's consent. It is derived so a revoke on the settings page updates the header.
    /// </summary>
    public string DataBoundaryStatus
    {
        get
        {
            if (Capture.IsPaused)
            {
                return "数据边界：已暂停";
            }

            var model = Settings.ModelConfig;
            if (model.IsPublicCloudEndpointSelected)
            {
                return model.IsPublicCloudConsentGranted
                    ? "数据边界：公网已授权"
                    : "数据边界：公网未授权";
            }

            return model.IsIntranetEndpointSelected
                ? "数据边界：企业内网"
                : "数据边界：仅本机";
        }
    }

    /// <summary>
    /// Tray tooltip: capture state plus the current data boundary, so pausing or switching to a
    /// public endpoint is visible without reopening the window.
    /// </summary>
    public string TrayStatusText
    {
        get
        {
            if (Capture.IsPaused)
            {
                return "时光 · 已暂停采集";
            }

            const string prefix = "数据边界：";
            var boundary = DataBoundaryStatus;
            var destination = boundary.StartsWith(prefix, StringComparison.Ordinal)
                ? boundary[prefix.Length..]
                : boundary;
            return $"时光 · 正在采集（{destination}）";
        }
    }

    /// <summary>
    /// True until the user has acknowledged that closing the window keeps capture running in the
    /// tray. A fresh install has no preferences file, so it also doubles as the first-run signal
    /// the host uses to show the window instead of starting tray-only.
    /// </summary>
    public bool IsFirstRun => _preferences?.Current.TrayNoticeSeen is not true;

    /// <summary>Controls the one-time tray explanation banner on the shell.</summary>
    public bool IsTrayNoticeVisible
    {
        get => _trayNoticeVisible;
        private set => SetProperty(ref _trayNoticeVisible, value);
    }

    /// <summary>
    /// True when the app ships a model editor but no model has been chosen yet. A fresh install has
    /// no default model, so every summary/timeline action fails until the user configures one; the
    /// shell surfaces this instead of letting the first failure look like a bug.
    /// </summary>
    public bool NeedsModelSetup =>
        Settings.ModelConfig.HasModelConfiguration && !Settings.ModelConfig.IsModelConfigured;

    /// <summary>Inverse of <see cref="NeedsModelSetup"/>; XAML cannot negate a parent-path binding.</summary>
    public bool IsModelConfigured => !NeedsModelSetup;

    /// <summary>True when a scheduled report job failed; surfaced as a header badge.</summary>
    public bool HasFailedJobs => Diagnostics.HasFailedJobs;

    /// <summary>
    /// True while the OS asks for high contrast. The theme toggle is hidden then: the shell forces
    /// the palette and the theme variant to the system's high contrast direction, so flipping
    /// light/dark in the app cannot take effect and would only mislead.
    /// </summary>
    public bool IsHighContrastActive => ShellTheme.IsHighContrast(_platformSettings);

    private void DismissTrayNotice()
    {
        IsTrayNoticeVisible = false;
        if (_preferences is null)
        {
            return;
        }

        _ = PersistTrayNoticeAsync();
    }

    private async Task PersistTrayNoticeAsync()
    {
        try
        {
            await _preferences!.SetTrayNoticeSeenAsync(true, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // The banner stays dismissed for this session; the next start explains it again.
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                "Desktop.ShellViewModel.PersistTrayNoticeAsync",
                ex);
        }
    }

    public bool IsExitRequested { get; set; }

    /// <summary>True while the exit button waits for the second, confirming click.</summary>
    public bool IsExitArmed => _exitArmed;

    /// <summary>Header button label; changes to 「确认退出」 while armed.</summary>
    public string ExitButtonText => _exitArmed ? "确认退出" : "退出";

    /// <summary>
    /// Explicit exit affordance; closing the window only hides it. Exiting stops capture, so the
    /// first click only arms the button — a second click within five seconds confirms. The control's
    /// AutomationProperties.Name stays 「退出应用」 so headless assertions and screen readers keep working.
    /// </summary>
    public void RequestExit()
    {
        if (!_exitArmed)
        {
            _exitArmed = true;
            OnPropertyChanged(nameof(IsExitArmed));
            OnPropertyChanged(nameof(ExitButtonText));
            _exitArmCts?.Cancel();
            _exitArmCts?.Dispose();
            _exitArmCts = new CancellationTokenSource();
            _ = ResetExitArmAsync(_exitArmCts.Token);
            return;
        }

        CancelExitArm();
        IsExitRequested = true;
        ExitRequested?.Invoke(this, EventArgs.Empty);
    }

    private async Task ResetExitArmAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!ct.IsCancellationRequested)
        {
            Dispatcher.UIThread.Post(CancelExitArm);
        }
    }

    private void CancelExitArm()
    {
        _exitArmCts?.Cancel();
        _exitArmCts?.Dispose();
        _exitArmCts = null;
        if (!_exitArmed)
        {
            return;
        }

        _exitArmed = false;
        OnPropertyChanged(nameof(IsExitArmed));
        OnPropertyChanged(nameof(ExitButtonText));
    }

    public async Task InitializeAsync()
    {
        await Capture.InitializeAsync();
        await Timeline.InitializeAsync();
        await Diagnostics.RefreshAsync();
        await Reports.InitializeAsync();
        if (Voice is not null)
        {
            await Voice.InitializeAsync();
        }

        if (Meetings is not null)
        {
            await Meetings.InitializeAsync();
        }
    }

    public void ShowTimeline() => NavigateTo(ShellSection.Timeline);

    public void ShowSearch()
    {
        NavigateTo(ShellSection.Search);
        // Ctrl+F 只切页、不聚焦输入框的话，用户还得再点一下才能打字。
        SearchFocusRequested?.Invoke(this, EventArgs.Empty);
    }

    public void ShowVoice() => NavigateTo(ShellSection.Voice);

    public void ShowDiagnostics() => NavigateTo(ShellSection.Diagnostics);

    public void ShowReports() => NavigateTo(ShellSection.Reports);

    /// <summary>
    /// Jumps to a section on the user's behalf (voice command, deep link, button). Skips the
    /// unsaved-changes gate: the intent is already explicit, and blocking it would look like a dead
    /// command. The edits stay in the view model, so returning to the page still shows them.
    /// </summary>
    private void NavigateTo(int section)
    {
        _suppressSectionGuard = true;
        try
        {
            SelectedSectionIndex = section;
        }
        finally
        {
            _suppressSectionGuard = false;
        }
    }

    private void SelectSection(string? value)
    {
        var lastSection = Meetings is null ? ShellSection.Diagnostics : ShellSection.Meetings;
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) &&
            index >= ShellSection.Timeline && index <= lastSection)
        {
            SelectedSectionIndex = index;
        }
    }

    private async Task RefreshCurrentAsync()
    {
        switch (SelectedSectionIndex)
        {
            case ShellSection.Diagnostics:
                await Diagnostics.RefreshCommand.ExecuteAsync(null);
                break;
            case ShellSection.Reports:
                await Reports.RefreshCommand.ExecuteAsync(null);
                break;
            case ShellSection.Meetings when Meetings is not null:
                await Meetings.RefreshCommand.ExecuteAsync(null);
                break;
            default:
                await Timeline.RefreshCommand.ExecuteAsync(null);
                break;
        }
    }

    public void Dispose()
    {
        Capture.StateChanged -= OnCaptureStateChanged;
        Capture.RestartRequested -= OnRestartBoundSettingSaved;
        Reports.ReportJobsChanged -= OnReportJobsChanged;
        Reports.InsightNavigationRequested -= OnInsightNavigationRequested;
        Reports.EvidenceNavigationRequested -= OnEvidenceNavigationRequested;
        Timeline.ReportRefreshRequested -= OnTimelineReportRefreshRequested;
        _exitArmCts?.Cancel();
        _exitArmCts?.Dispose();
        _exitArmCts = null;
        _sectionArmCts?.Cancel();
        _sectionArmCts?.Dispose();
        _sectionArmCts = null;
        if (_voiceNavigation is not null)
        {
            _voiceNavigation.TimelineRequested -= OnTimelineRequested;
            _voiceNavigation.ReportsRequested -= OnReportsRequested;
            _voiceNavigation.ExitRequested -= OnExitRequested;
        }

        if (Search is not null)
        {
            Search.NavigationRequested -= OnEvidenceNavigationRequested;
            Search.Dispose();
        }

        if (Meetings is not null)
        {
            Meetings.EvidenceNavigationRequested -= OnEvidenceNavigationRequested;
            Meetings.Dispose();
        }

        if (_platformSettings is not null)
        {
            _platformSettings.ColorValuesChanged -= OnPlatformColorValuesChanged;
        }

        Settings.ModelConfig.PropertyChanged -= OnModelConfigPropertyChanged;
        Settings.RestartRequested -= OnRestartBoundSettingSaved;
        Settings.OnboardingRequested -= OnOnboardingRequested;
        Diagnostics.PropertyChanged -= OnDiagnosticsPropertyChanged;
        Diagnostics.VoicePageRequested -= OnVoicePageRequested;
        if (Voice is not null)
        {
            Voice.RestartRequested -= OnRestartBoundSettingSaved;
        }

        if (Data is not null)
        {
            Data.RestartRequested -= OnDataRestartRequested;
        }

        if (Onboarding is not null)
        {
            Onboarding.CloseRequested -= OnOnboardingClosed;
            Onboarding.StateChanged -= OnOnboardingStateChanged;
            Onboarding.RestartRequested -= OnOnboardingRestartRequested;
        }

        Timeline.Dispose();
        Capture.Dispose();
        Diagnostics.Dispose();
        Settings.Dispose();
        Reports.Dispose();
        Data?.Dispose();
        Voice?.Dispose();
    }

    private void OnCaptureStateChanged(object? sender, EventArgs e)
    {
        CaptureStatus = Capture.CaptureStateText;
        OnPropertyChanged(nameof(DataBoundaryStatus));
        OnPropertyChanged(nameof(TrayStatusText));
    }

    private void OnReportJobsChanged(object? sender, EventArgs e) =>
        _ = Diagnostics.RefreshCommand.ExecuteAsync(null);

    private void OnInsightNavigationRequested(object? sender, InsightTimelineRequest request)
    {
        NavigateTo(ShellSection.Timeline);
        _ = Timeline.NavigateToDateAsync(request.Date, request.AppName, request.Source);
    }

    private void OnTimelineReportRefreshRequested(object? sender, EventArgs e) =>
        NavigateTo(ShellSection.Reports);

    private async Task OpenOnboardingAsync()
    {
        if (Onboarding is null)
        {
            return;
        }

        await Onboarding.ReopenAsync();
        IsOnboardingVisible = true;
    }

    private void OnOnboardingRequested(object? sender, EventArgs e) => _ = OpenOnboardingAsync();

    private void OnOnboardingStateChanged(object? sender, EventArgs e) =>
        OnPropertyChanged(nameof(ShowOnboardingHint));

    private void OnOnboardingRestartRequested(object? sender, EventArgs e) => OnRestartRequested();

    private void OnOnboardingClosed(object? sender, OnboardingClosedEventArgs e)
    {
        IsOnboardingVisible = false;
        if (e.OpenReports)
        {
            NavigateTo(ShellSection.Reports);
        }
    }

    private void OnPlatformColorValuesChanged(object? sender, PlatformColorValues values) =>
        Dispatcher.UIThread.Post(() => OnPropertyChanged(nameof(IsHighContrastActive)));

    private void OnDiagnosticsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DiagnosticsViewModel.HasFailedJobs))
        {
            OnPropertyChanged(nameof(HasFailedJobs));
        }
    }

    private void OnModelConfigPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ModelConfigurationEditorViewModel.IsModelConfigured))
        {
            OnPropertyChanged(nameof(NeedsModelSetup));
            OnPropertyChanged(nameof(IsModelConfigured));
        }

        OnPropertyChanged(nameof(DataBoundaryStatus));
        OnPropertyChanged(nameof(TrayStatusText));
    }

    private void OnTimelineRequested(object? sender, EventArgs e) => RunOnUiThread(ShowTimeline);

    private void OnReportsRequested(object? sender, EventArgs e) => RunOnUiThread(ShowReports);

    private void OnVoicePageRequested(object? sender, EventArgs e) => RunOnUiThread(ShowVoice);

    private void OnEvidenceNavigationRequested(object? sender, EvidenceNavigationRequest request)
    {
        NavigateTo(ShellSection.Timeline);
        _ = NavigateTimelineAsync(request);
    }

    /// <summary>
    /// Voice commands run on the audio session thread; every UI-bound mutation (tab index, exit,
    /// restart) has to be marshalled or Avalonia throws "Call from invalid thread" and the session dies.
    /// </summary>
    private static void RunOnUiThread(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }

    private async Task NavigateTimelineAsync(EvidenceNavigationRequest request)
    {
        try
        {
            await Timeline.NavigateToEventAsync(request.LocalDate, request.EventId);
        }
        catch (OperationCanceledException ex)
        {
            // 导航期间取消属预期，静默降级。
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace("Desktop.ShellViewModel.NavigateTimelineAsync", ex);
        }
    }

    private void OnExitRequested(object? sender, EventArgs e) => RunOnUiThread(() =>
    {
        IsExitRequested = true;
        ExitRequested?.Invoke(this, EventArgs.Empty);
    });

    private void OnRestartRequested() => RestartRequested?.Invoke();

    private void OnRestartBoundSettingSaved(object? sender, EventArgs e) => RunOnUiThread(OnRestartRequested);

    private void OnDataRestartRequested(object? sender, EventArgs e) => RunOnUiThread(() => RestartRequested?.Invoke());
}
