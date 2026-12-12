using System.ComponentModel;
using System.Globalization;
using AiAssistant.Application.Ports;
using AiAssistant.Desktop.Dialogs;
using AiAssistant.Desktop.Services;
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
    private readonly Func<bool>? _isCaptureStarted;
    private int _selectedWorkspaceIndex;
    private readonly VoiceNavigationHub? _voiceNavigation;
    private readonly ShellNavigationHub _navigationHub;
    private bool _trayNoticeVisible;
    private bool _isShortcutHelpVisible;
    private bool _isOnboardingVisible;
    private bool _sidebarCollapsed;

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
        SettingsViewModel? settings = null,
        ShellNavigationHub? navigationHub = null,
        string? dataDirectory = null,
        Func<bool>? isCaptureStarted = null)
    {
        _preferences = preferences;
        _isCaptureStarted = isCaptureStarted;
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
        GeneralSettings = new GeneralSettingsViewModel(
            _preferences,
            dataDirectory,
            ApplyThemeChoice,
            () => IsShortcutHelpVisible = true,
            () => _ = OpenOnboardingAsync());
        SettingsWindow = new SettingsWindowViewModel(Settings, Capture, Voice, Data, Reports, GeneralSettings);
        _voiceNavigation = voiceNavigation;
        _navigationHub = navigationHub ?? new ShellNavigationHub();
        // Workspace view models created by tests or alternate hosts may not have received the hub
        // in their constructors; the shell is the single owner and pushes the same instance to all.
        Timeline.Navigation = _navigationHub;
        Reports.Navigation = _navigationHub;
        if (Meetings is not null)
        {
            Meetings.Navigation = _navigationHub;
        }
        Diagnostics.Navigation = _navigationHub;
        // 窗口级快捷键与深链按钮在覆盖整个窗口的层打开时不可用：Ctrl+数字 / Ctrl+F / F5 不应作用于
        // 遮罩背后的页面，首启向导期间也不应再叠一层快捷键帮助。F1 与 Esc 仍用于关闭已打开的帮助。
        SelectWorkspaceCommand = new RelayCommand<string>(SelectWorkspace, _ => !IsWindowModalOpen);
        ShowSearchCommand = new RelayCommand(ShowSearch, () => !IsWindowModalOpen);
        RefreshCurrentCommand = new AsyncRelayCommand(RefreshCurrentAsync, () => !IsWindowModalOpen);
        ToggleThemeCommand = new RelayCommand(ToggleTheme);
        RequestQuitCommand = new AsyncRelayCommand(RequestQuitAsync);
        OpenSettingsCommand = new RelayCommand(() => ShowSettings(LastSettingsCategory));
        OpenModelSettingsCommand = new RelayCommand(() => ShowSettings(SettingsCategory.Model));
        OpenDiagnosticsCommand = new RelayCommand(ShowDiagnostics);
        OpenAboutCommand = new RelayCommand(() => AboutRequested?.Invoke());
        HideWindowCommand = new RelayCommand(() => HideRequested?.Invoke());
        ToggleSidebarCommand = new RelayCommand(() => IsSidebarCollapsed = !IsSidebarCollapsed);
        DismissTrayNoticeCommand = new RelayCommand(DismissTrayNotice);
        OpenOnboardingCommand = new AsyncRelayCommand(OpenOnboardingAsync, () => Onboarding is not null);
        ToggleShortcutHelpCommand = new RelayCommand(
            () => IsShortcutHelpVisible = !IsShortcutHelpVisible,
            () => !IsOnboardingVisible);
        CloseShortcutHelpCommand = new RelayCommand(() => IsShortcutHelpVisible = false);
        // 全新安装没有 preferences.json：先显示窗口并说明"关闭＝隐藏到托盘"，
        // 用户确认过一次后才回到托盘常驻启动，避免首次运行看起来"什么都没发生"。
        _trayNoticeVisible = IsFirstRun;

        _navigationHub.WorkspaceRequested += OnWorkspaceRequested;
        _navigationHub.SettingsRequested += OnSettingsRequested;
        _navigationHub.DiagnosticsRequested += OnDiagnosticsRequested;
        _navigationHub.ShortcutsRequested += OnShortcutsRequested;
        _navigationHub.QuitRequested += OnQuitRequested;

        if (_platformSettings is not null)
        {
            _platformSettings.ColorValuesChanged += OnPlatformColorValuesChanged;
        }
        Capture.StateChanged += OnCaptureStateChanged;
        Reports.ReportJobsChanged += OnReportJobsChanged;
        Reports.InsightNavigationRequested += OnInsightNavigationRequested;
        Reports.EvidenceNavigationRequested += OnEvidenceNavigationRequested;
        Timeline.ReportRefreshRequested += OnTimelineReportRefreshRequested;
        if (Onboarding is not null)
        {
            Onboarding.CloseRequested += OnOnboardingClosed;
            Onboarding.StateChanged += OnOnboardingStateChanged;
            Onboarding.RestartRequested += OnOnboardingRestartRequested;
            Onboarding.PropertyChanged += OnOnboardingPropertyChanged;
            _isOnboardingVisible = Onboarding.ShouldShow;
        }

        Settings.OnboardingRequested += OnOnboardingRequested;
        Settings.ProjectsChanged += OnProjectsChanged;
        Timeline.SetModelSetupState(NeedsModelSetup);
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

        Settings.ModelConfig.PropertyChanged += OnModelConfigPropertyChanged;
        Diagnostics.PropertyChanged += OnDiagnosticsPropertyChanged;
        Diagnostics.VoicePageRequested += OnVoicePageRequested;
        // Restart-bound settings now go through the settings window's save/discard prompt instead
        // of relaunching the process on save.
        SettingsWindow.RestartRequested += OnRestartRequested;
        if (Data is not null)
        {
            // Restore is explicit in the data page; restart only after the user confirms.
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

    /// <summary>The independent settings window's view model, always constructed by the shell.</summary>
    public SettingsWindowViewModel SettingsWindow { get; }

    /// <summary>Immediate general settings: theme, startup and data directory.</summary>
    public GeneralSettingsViewModel GeneralSettings { get; }

    public ReportsViewModel Reports { get; }

    public VoiceControlViewModel? Voice { get; }

    public bool HasVoice => Voice is not null;

    public SearchViewModel? Search { get; }

    public DataManagementViewModel? Data { get; }

    public MeetingsViewModel? Meetings { get; }

    public OnboardingViewModel? Onboarding { get; }

    public bool HasOnboarding => Onboarding is not null;

    /// <summary>Raised when the settings window should be shown or activated.</summary>
    public event Action<SettingsCategory>? SettingsRequested;

    /// <summary>Raised when the diagnostics window should be shown or activated.</summary>
    public event Action? DiagnosticsRequested;

    /// <summary>Raised by Ctrl+W / menu so the window can hide without stopping capture.</summary>
    public event Action? HideRequested;

    /// <summary>
    /// Raised when a layer that covers the whole main window (shortcut help, first-run wizard)
    /// opens. Settings is an independent top-level window, so opening these from its general page
    /// must also raise the main window above it; the host owns that window shuffle.
    /// </summary>
    public event Action? MainWindowActivationRequested;

    public int SelectedWorkspaceIndex
    {
        get => _selectedWorkspaceIndex;
        set
        {
            var clamped = Math.Clamp(value, 0, 3);
            if (clamped == _selectedWorkspaceIndex)
            {
                return;
            }

            _selectedWorkspaceIndex = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedWorkspaceKind));
            OnPropertyChanged(nameof(CurrentWorkspace));
        }
    }

    public WorkspaceKind SelectedWorkspaceKind => (WorkspaceKind)_selectedWorkspaceIndex;

    /// <summary>The DataContext for the content host; DataTemplates in MainWindow pick the view.</summary>
    public object CurrentWorkspace => SelectedWorkspaceKind switch
    {
        WorkspaceKind.Search when Search is not null => Search,
        WorkspaceKind.Reports => Reports,
        WorkspaceKind.Meetings when Meetings is not null => Meetings,
        _ => Timeline,
    };

    public bool IsSidebarCollapsed
    {
        get => _sidebarCollapsed;
        set
        {
            if (SetProperty(ref _sidebarCollapsed, value))
            {
                OnPropertyChanged(nameof(SidebarWidth));
            }
        }
    }

    /// <summary>232 expanded / 64 collapsed; MainWindow binds the sidebar Border.Width to this.</summary>
    public double SidebarWidth => IsSidebarCollapsed ? DesignTokens.Space.SidebarCollapsed : DesignTokens.Space.Sidebar;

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
                if (value)
                {
                    MainWindowActivationRequested?.Invoke();
                }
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

    public IRelayCommand<string> SelectWorkspaceCommand { get; }

    public IRelayCommand ShowSearchCommand { get; }

    public IAsyncRelayCommand RefreshCurrentCommand { get; }

    public IRelayCommand ToggleThemeCommand { get; }

    public IRelayCommand OpenSettingsCommand { get; }

    /// <summary>Status-bar model warning opens the settings window on the model category.</summary>
    public IRelayCommand OpenModelSettingsCommand { get; }

    public IRelayCommand OpenDiagnosticsCommand { get; }

    public IRelayCommand OpenAboutCommand { get; }

    /// <summary>Raised when the user asks for the about box; ShellApp owns the window.</summary>
    public event Action? AboutRequested;

    /// <summary>Last category chosen; menu/tray reopen there, explicit deep links still override.</summary>
    public SettingsCategory LastSettingsCategory { get; set; } = SettingsCategory.General;

    public IRelayCommand HideWindowCommand { get; }

    public IRelayCommand ToggleSidebarCommand { get; }

    /// <summary>
    /// Explicit quit. Asks the attached <see cref="IDialogService"/> to confirm because quitting
    /// stops capture; without a dialog service (headless tests) it stays in the app.
    /// </summary>
    public IAsyncRelayCommand RequestQuitCommand { get; }

    private IDialogService? _dialogService;

    /// <summary>Attached by <c>ShellApp</c> once the main window exists; tests may inject a fake.</summary>
    public IDialogService? DialogService
    {
        get => _dialogService;
        set
        {
            _dialogService = value;
            Timeline.DialogService = value;
            if (Data is not null)
            {
                Data.DialogService = value;
            }
        }
    }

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
                if (value)
                {
                    MainWindowActivationRequested?.Invoke();
                }
            }
        }
    }

    /// <summary>Commands whose availability depends on <see cref="IsWindowModalOpen"/> re-evaluate here.</summary>
    private void NotifyShortcutCommands()
    {
        SelectWorkspaceCommand.NotifyCanExecuteChanged();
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

    /// <summary>macOS uses the native application menu instead of the in-window ☰ button.</summary>
    public bool ShowsAppMenuButton { get; } = !OperatingSystem.IsMacOS();

    private void ToggleTheme()
    {
        var next = ThemeVariant == ThemeVariant.Dark ? ThemeVariant.Light : ThemeVariant.Dark;
        ThemeVariant = next;
        PersistTheme(next);
        GeneralSettings.SyncTheme(next == ThemeVariant.Dark ? ThemeChoice.Dark : ThemeChoice.Light);
    }

    /// <summary>Applies an explicit system/light/dark choice from the settings window.</summary>
    private void ApplyThemeChoice(ThemeChoice choice)
    {
        var preference = ThemeService.ToPreference(choice);
        ThemeVariant = ThemeService.Resolve(
            preference,
            environment: null,
            OsThemeVariant(),
            ShellTheme.IsHighContrast(_platformSettings));
        _ = PersistThemeAsync(preference);
        GeneralSettings.SyncTheme(choice);
    }

    private ThemeVariant OsThemeVariant() =>
        _platformSettings?.GetColorValues().ThemeVariant == PlatformThemeVariant.Dark
            ? ThemeVariant.Dark
            : ThemeVariant.Light;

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
        var preferences = _preferences;
        if (preferences is null)
        {
            return;
        }

        try
        {
            await preferences.SetThemeAsync(theme, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // A theme that cannot be saved still applies for this session; the next start falls back.
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                "Desktop.ShellViewModel.PersistThemeAsync",
                ex);
        }
    }

    /// <summary>
    /// Honest capture state for the status bar. First-run onboarding deliberately defers capture
    /// until privacy is accepted or the wizard is skipped, so claiming "capturing" while nothing
    /// is recorded (and the wizard itself says capture starts later) would be a privacy lie.
    /// </summary>
    public string CaptureStatus =>
        _isCaptureStarted?.Invoke() == false
            ? "采集尚未开始 · 完成首启设置后开始"
            : Capture.CaptureStateText;

    /// <summary>Green status dot only while capture is actually running (not deferred, not paused).</summary>
    public bool IsCaptureRunning => _isCaptureStarted?.Invoke() != false && !Capture.IsPaused;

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

    /// <summary>
    /// Quit is a destructive action: it stops capture and background jobs. The confirmation belongs
    /// in a modal dialog, not in a second click on the same button; without a dialog service the app
    /// stays running so a mis-wired host cannot close it silently.
    /// </summary>
    public async Task RequestQuitAsync()
    {
        if (IsExitRequested)
        {
            return;
        }

        var dialogs = DialogService;
        if (dialogs is null)
        {
            return;
        }

        var message = SettingsWindow.HasUnsavedChanges
            ? "退出会停止采集与后台任务，并丢弃设置窗口中未保存的修改。确定要退出吗？"
            : "退出会停止采集与后台任务。确定要退出吗？";
        var confirmed = await dialogs.ConfirmAsync(
            new DialogConfirmRequest(
                Title: "退出时光",
                Message: message,
                ConfirmText: "退出",
                CancelText: "取消",
                Destructive: true,
                DefaultConfirm: false),
            CancellationToken.None);

        if (!confirmed)
        {
            return;
        }

        IsExitRequested = true;
        ExitRequested?.Invoke(this, EventArgs.Empty);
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

    public void ShowTimeline() => SelectedWorkspaceIndex = (int)WorkspaceKind.Timeline;

    public void ShowSearch()
    {
        SelectedWorkspaceIndex = (int)WorkspaceKind.Search;
        // Ctrl+F 只切页、不聚焦输入框的话，用户还得再点一下才能打字。
        SearchFocusRequested?.Invoke(this, EventArgs.Empty);
    }

    public void ShowReports() => SelectedWorkspaceIndex = (int)WorkspaceKind.Reports;

    public void ShowMeetings() => SelectedWorkspaceIndex = (int)WorkspaceKind.Meetings;

    /// <summary>Voice is configuration now, not a workspace; open the settings window on that category.</summary>
    public void ShowVoice() => ShowSettings(SettingsCategory.Voice);

    /// <summary>Diagnostics is an independent window owned by <c>ShellApp</c>.</summary>
    public void ShowDiagnostics() => DiagnosticsRequested?.Invoke();

    /// <summary>Opens/activates the settings window and selects the requested category.</summary>
    public void ShowSettings(SettingsCategory category)
    {
        LastSettingsCategory = category;
        SettingsWindow.SelectCategory(category);
        SettingsRequested?.Invoke(category);
    }

    private void SelectWorkspace(string? value)
    {
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) &&
            index is >= (int)WorkspaceKind.Timeline and <= (int)WorkspaceKind.Meetings)
        {
            SelectedWorkspaceIndex = index;
        }
    }

    private async Task RefreshCurrentAsync()
    {
        switch (SelectedWorkspaceKind)
        {
            case WorkspaceKind.Search when Search?.SearchCommand.CanExecute(null) == true:
                await Search.SearchCommand.ExecuteAsync(null);
                break;
            case WorkspaceKind.Reports:
                await Reports.RefreshCommand.ExecuteAsync(null);
                break;
            case WorkspaceKind.Meetings when Meetings is not null:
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
        Reports.ReportJobsChanged -= OnReportJobsChanged;
        Reports.InsightNavigationRequested -= OnInsightNavigationRequested;
        Reports.EvidenceNavigationRequested -= OnEvidenceNavigationRequested;
        Timeline.ReportRefreshRequested -= OnTimelineReportRefreshRequested;
        _navigationHub.WorkspaceRequested -= OnWorkspaceRequested;
        _navigationHub.SettingsRequested -= OnSettingsRequested;
        _navigationHub.DiagnosticsRequested -= OnDiagnosticsRequested;
        _navigationHub.ShortcutsRequested -= OnShortcutsRequested;
        _navigationHub.QuitRequested -= OnQuitRequested;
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
        SettingsWindow.RestartRequested -= OnRestartRequested;
        Settings.RestartRequested -= OnRestartBoundSettingSaved;
        Settings.OnboardingRequested -= OnOnboardingRequested;
        Settings.ProjectsChanged -= OnProjectsChanged;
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
            Onboarding.PropertyChanged -= OnOnboardingPropertyChanged;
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
        OnPropertyChanged(nameof(CaptureStatus));
        OnPropertyChanged(nameof(IsCaptureRunning));
        OnPropertyChanged(nameof(DataBoundaryStatus));
        OnPropertyChanged(nameof(TrayStatusText));
    }

    private void OnOnboardingPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // The privacy step starts capture before advancing to the done step; the status bar must
        // flip from "not started" to "capturing" at that exact moment.
        if (e.PropertyName is nameof(OnboardingViewModel.CurrentStepIndex) or nameof(OnboardingViewModel.State))
        {
            OnPropertyChanged(nameof(CaptureStatus));
            OnPropertyChanged(nameof(IsCaptureRunning));
            OnPropertyChanged(nameof(TrayStatusText));
        }
    }

    private void OnReportJobsChanged(object? sender, EventArgs e) =>
        _ = Diagnostics.RefreshCommand.ExecuteAsync(null);

    private void OnInsightNavigationRequested(object? sender, InsightTimelineRequest request)
    {
        ShowTimeline();
        _ = Timeline.NavigateToDateAsync(request.Date, request.AppName, request.Source);
    }

    private void OnTimelineReportRefreshRequested(object? sender, EventArgs e) => ShowReports();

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

    private void OnProjectsChanged(object? sender, EventArgs e) =>
        _ = Timeline.RefreshProjectsAsync();

    private void OnOnboardingRestartRequested(object? sender, EventArgs e) => OnRestartRequested();

    private void OnOnboardingClosed(object? sender, OnboardingClosedEventArgs e)
    {
        IsOnboardingVisible = false;
        OnPropertyChanged(nameof(CaptureStatus));
        OnPropertyChanged(nameof(IsCaptureRunning));
        OnPropertyChanged(nameof(TrayStatusText));
        if (e.OpenReports)
        {
            ShowReports();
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
            // Workspace views own their empty states now; push the shared model readiness instead of
            // making them reach back into the shell through a parent-DataContext cast.
            Timeline.SetModelSetupState(NeedsModelSetup);
        }

        OnPropertyChanged(nameof(DataBoundaryStatus));
        OnPropertyChanged(nameof(TrayStatusText));
    }

    private void OnTimelineRequested(object? sender, EventArgs e) => RunOnUiThread(ShowTimeline);

    private void OnReportsRequested(object? sender, EventArgs e) => RunOnUiThread(ShowReports);

    private void OnVoicePageRequested(object? sender, EventArgs e) =>
        RunOnUiThread(() => ShowSettings(SettingsCategory.Voice));

    private void OnWorkspaceRequested(WorkspaceKind kind) =>
        RunOnUiThread(() => SelectedWorkspaceIndex = (int)kind);

    private void OnSettingsRequested(SettingsCategory category) =>
        RunOnUiThread(() => ShowSettings(category));

    private void OnDiagnosticsRequested() => RunOnUiThread(ShowDiagnostics);

    private void OnShortcutsRequested() => RunOnUiThread(() => IsShortcutHelpVisible = true);

    private void OnQuitRequested() => RunOnUiThread(() => _ = RequestQuitAsync());

    private void OnEvidenceNavigationRequested(object? sender, EvidenceNavigationRequest request)
    {
        ShowTimeline();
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

    private void OnExitRequested(object? sender, EventArgs e) =>
        RunOnUiThread(() => _ = RequestQuitAsync());

    private void OnRestartRequested() => RestartRequested?.Invoke();

    private void OnRestartBoundSettingSaved(object? sender, EventArgs e) => RunOnUiThread(OnRestartRequested);

    private void OnDataRestartRequested(object? sender, EventArgs e) => RunOnUiThread(() => RestartRequested?.Invoke());
}
