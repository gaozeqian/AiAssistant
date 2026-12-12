using System.ComponentModel;
using AiAssistant.Application.Ports;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiAssistant.Desktop.ViewModels;

/// <summary>
/// Global settings: model endpoints and their consent, the read-only local MCP listener, and the
/// first-run wizard entry point. <see cref="DiagnosticsViewModel"/> answers "is something broken right
/// now"; this type owns what the user configures. The two were one class until the settings page was
/// split off the diagnostics page, which left every setting reachable only through a type named
/// "diagnostics" and settings errors displayed on a different page than the control that raised them.
/// </summary>
public sealed class SettingsViewModel : ObservableObject, IUnsavedChangesSource, IDisposable
{
    private readonly ILocalMcpControl? _mcp;
    private readonly IUserPreferencesAdmin? _userPreferences;
    private readonly IVectorRebuildProgressSource? _vectorRebuild;
    private string _errorMessage = string.Empty;
    private string _mcpStatusText = "本地 MCP 默认关闭";
    private string _mcpTokenText = "点击“显示令牌”获取本地凭据";
    private string _mcpPortStatusMessage = string.Empty;
    private string _mcpPortSourceText = "端口使用默认值 47831。";
    private bool _mcpEnabled;
    private bool _mcpLockedByEnvironment;
    private int _mcpPort = 47831;
    private int _savedMcpPort = 47831;
    private string _vectorRebuildStatus = string.Empty;
    private bool _hasVectorRebuildStatus;

    public SettingsViewModel(
        ILocalMcpControl? mcp = null,
        IModelConfigurationAdmin? modelConfiguration = null,
        IUserPreferencesAdmin? userPreferences = null,
        IPublicCloudConsentAdmin? publicCloudConsent = null,
        IModelConnectionTester? connectionTester = null,
        IVectorRebuildProgressSource? vectorRebuildProgress = null,
        ILocalModelAdvisor? localModelAdvisor = null,
        IProjectRepository? projectRepository = null,
        ICalendarSyncService? calendarSync = null,
        ICalendarCredentialAdmin? calendarCredentials = null)
    {
        _mcp = mcp;
        _userPreferences = userPreferences;
        _vectorRebuild = vectorRebuildProgress;
        ModelConfig = new ModelConfigurationEditorViewModel(modelConfiguration, publicCloudConsent, connectionTester);
        ModelAdvisor = new LocalModelAdvisorViewModel(localModelAdvisor, ModelConfig);
        Projects = new ProjectSettingsViewModel(projectRepository, userPreferences);
        Projects.ProjectsChanged += (_, _) => ProjectsChanged?.Invoke(this, EventArgs.Empty);
        _ = Projects.InitializeAsync();
        Calendar = new CalendarSettingsViewModel(userPreferences, calendarSync, calendarCredentials);
        _ = Calendar.InitializeAsync();
        ReopenOnboardingCommand = new RelayCommand(() => OnboardingRequested?.Invoke(this, EventArgs.Empty));
        RevealMcpTokenCommand = new AsyncRelayCommand(RevealMcpTokenAsync);
        RotateMcpTokenCommand = new AsyncRelayCommand(RotateMcpTokenAsync);
        ToggleMcpEnabledCommand = new AsyncRelayCommand(ToggleMcpEnabledAsync);
        SaveMcpPortCommand = new AsyncRelayCommand(SaveMcpPortAsync);
        if (_userPreferences is not null)
        {
            McpPort = _userPreferences.Current.McpPort;
        }

        _savedMcpPort = McpPort;
        ModelConfig.PropertyChanged += OnModelConfigPropertyChanged;
        if (_vectorRebuild is not null)
        {
            _vectorRebuild.ProgressChanged += OnVectorRebuildProgress;
        }

        // The listener's state lives in this process and only changes through this view model, so one
        // read at construction is enough; the diagnostics page used to re-read it on every refresh.
        if (_mcp?.GetSnapshot() is { } mcpSnapshot)
        {
            _mcpEnabled = mcpSnapshot.Enabled;
            _mcpLockedByEnvironment = mcpSnapshot.LockedByEnvironment;
            _mcpPortSourceText = FormatMcpPortSource(mcpSnapshot);
            _mcpStatusText = DiagnosticsDisplayFormatter.FormatMcpStatus(mcpSnapshot);
        }
        else
        {
            _mcpStatusText = "本地 MCP 未接入";
        }
    }

    /// <summary>Model endpoint form, write-only secrets and the public-cloud consent flow.</summary>
    public ModelConfigurationEditorViewModel ModelConfig { get; }

    /// <summary>Read-only discovery of local runtimes; fills the form but never saves it.</summary>
    public LocalModelAdvisorViewModel ModelAdvisor { get; }

    /// <summary>Project taxonomy and deterministic rules used by report attribution.</summary>
    public ProjectSettingsViewModel Projects { get; }

    /// <summary>Read-only calendar source used as report context (never uploaded).</summary>
    public CalendarSettingsViewModel Calendar { get; }

    /// <summary>Latest vector-rebuild stage, shown next to the model configuration card.</summary>
    public string VectorRebuildStatus
    {
        get => _vectorRebuildStatus;
        private set => SetProperty(ref _vectorRebuildStatus, value);
    }

    public bool HasVectorRebuildStatus
    {
        get => _hasVectorRebuildStatus;
        private set => SetProperty(ref _hasVectorRebuildStatus, value);
    }

    /// <summary>Failure of the last settings action, shown on the settings page next to the controls.</summary>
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

    /// <summary>Raised when the user wants to see the first-run wizard again.</summary>
    public event EventHandler? OnboardingRequested;

    /// <summary>Bubbled from the project editor so the timeline can reload its assignment options.</summary>
    public event EventHandler? ProjectsChanged;

    public IRelayCommand ReopenOnboardingCommand { get; }

    public IAsyncRelayCommand RevealMcpTokenCommand { get; }

    public IAsyncRelayCommand RotateMcpTokenCommand { get; }

    public IAsyncRelayCommand ToggleMcpEnabledCommand { get; }

    public IAsyncRelayCommand SaveMcpPortCommand { get; }

    public bool HasMcpControl => _mcp is not null;

    /// <summary>False when the host did not wire the preference admin (headless tests).</summary>
    public bool HasMcpPortSetting => _userPreferences is not null;

    public string McpStatusText
    {
        get => _mcpStatusText;
        private set => SetProperty(ref _mcpStatusText, value);
    }

    public bool McpEnabled
    {
        get => _mcpEnabled;
        private set => SetProperty(ref _mcpEnabled, value);
    }

    public int McpPort
    {
        get => _mcpPort;
        set
        {
            if (SetProperty(ref _mcpPort, value))
            {
                OnPropertyChanged(nameof(HasUnsavedChanges));
                OnPropertyChanged(nameof(HasUnsavedMcpChanges));
            }
        }
    }

    /// <summary>Model form or MCP port edited but not saved.</summary>
    public bool HasUnsavedChanges => HasUnsavedModelChanges || HasUnsavedMcpChanges;

    /// <summary>Model category dirty state; MCP is a separate settings category.</summary>
    public bool HasUnsavedModelChanges => ModelConfig.HasUnsavedChanges;

    /// <summary>MCP category dirty state; model edits must not block switching the MCP category.</summary>
    public bool HasUnsavedMcpChanges => McpPort != _savedMcpPort;

    /// <summary>Restores the port field to the last saved value.</summary>
    public void DiscardMcpPort()
    {
        McpPort = _savedMcpPort;
        McpPortStatusMessage = string.Empty;
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(HasUnsavedMcpChanges));
    }

    private void OnModelConfigPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ModelConfigurationEditorViewModel.HasUnsavedChanges))
        {
            OnPropertyChanged(nameof(HasUnsavedChanges));
        }
    }

    public string McpPortStatusMessage
    {
        get => _mcpPortStatusMessage;
        private set => SetProperty(ref _mcpPortStatusMessage, value);
    }

    /// <summary>True when the deployment pins the switch for this process.</summary>
    public bool McpLockedByEnvironment
    {
        get => _mcpLockedByEnvironment;
        private set => SetProperty(ref _mcpLockedByEnvironment, value);
    }

    /// <summary>Raised when a saved setting only takes effect in a new process.</summary>
    public event EventHandler? RestartRequested;

    /// <summary>Explains which source the effective port came from.</summary>
    public string McpPortSourceText
    {
        get => _mcpPortSourceText;
        private set => SetProperty(ref _mcpPortSourceText, value);
    }

    public string McpTokenText
    {
        get => _mcpTokenText;
        private set => SetProperty(ref _mcpTokenText, value);
    }

    private async Task RevealMcpTokenAsync()
    {
        if (_mcp is null)
        {
            return;
        }

        try
        {
            McpTokenText = await _mcp.RevealTokenAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        {
            ErrorMessage = "无法读取本地 MCP 令牌，请检查系统密钥库权限。";
        }
    }

    private async Task RotateMcpTokenAsync()
    {
        if (_mcp is null)
        {
            return;
        }

        try
        {
            McpTokenText = await _mcp.RotateTokenAsync(CancellationToken.None);
            McpStatusText = DiagnosticsDisplayFormatter.FormatMcpStatus(_mcp.GetSnapshot());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        {
            ErrorMessage = "无法轮换本地 MCP 令牌，请检查系统密钥库权限。";
        }
    }

    private async Task ToggleMcpEnabledAsync()
    {
        if (_mcp is null)
        {
            return;
        }

        try
        {
            await _mcp.SetEnabledAsync(!McpEnabled, CancellationToken.None);
            McpEnabled = _mcp.GetSnapshot().Enabled;
            McpStatusText = DiagnosticsDisplayFormatter.FormatMcpStatus(_mcp.GetSnapshot());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        {
            ErrorMessage = "无法更新本地 MCP 开关，请检查权限或端口占用。";
            // Revert the optimistic toggle so the control reflects the real (unchanged) state.
            OnPropertyChanged(nameof(McpEnabled));
        }
    }

    private async Task SaveMcpPortAsync()
    {
        if (_userPreferences is null)
        {
            return;
        }

        try
        {
            await _userPreferences.SetMcpPortAsync(McpPort, CancellationToken.None);
            McpPort = _userPreferences.Current.McpPort;
            _savedMcpPort = McpPort;
            OnPropertyChanged(nameof(HasUnsavedChanges));
            OnPropertyChanged(nameof(HasUnsavedMcpChanges));
            McpPortStatusMessage = "端口已保存，正在重启应用…";
            // The live options still describe the startup resolution, so state the post-save truth
            // instead of re-deriving from a snapshot that has not been rebuilt yet.
            McpPortSourceText = $"端口已保存为 {McpPort}。";
            RestartRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or IOException or UnauthorizedAccessException)
        {
            McpPortStatusMessage = ex is ArgumentOutOfRangeException
                ? ex.Message
                : "端口保存失败，请检查数据目录权限。";
        }
    }

    /// <summary>
    /// Describes whether the effective MCP port came from the page or from the deployment defaults.
    /// Environment variable names stay out of the UI: they are an operator detail, not a user choice.
    /// </summary>
    private static string FormatMcpPortSource(LocalMcpSnapshot snapshot) => snapshot switch
    {
        { PortFromUi: true, PortFromEnvironment: true } => "端口来自界面保存值；部署初值仅在首次启动时使用。",
        { PortFromUi: true } => "端口来自界面保存值。",
        { PortFromEnvironment: true } => "端口来自部署初值；在此保存后以界面值为准。",
        _ => "端口使用默认值 47831。"
    };

    private void OnVectorRebuildProgress(object? sender, VectorRebuildProgress progress)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyVectorRebuildProgress(progress);
        }
        else
        {
            Dispatcher.UIThread.Post(() => ApplyVectorRebuildProgress(progress));
        }
    }

    private void ApplyVectorRebuildProgress(VectorRebuildProgress progress)
    {
        HasVectorRebuildStatus = true;
        VectorRebuildStatus = progress.Stage == VectorRebuildStage.Failed
            ? "向量索引重建失败；检索暂时使用关键词，后台会自动重试。"
            : progress.Percent is { } percent
                ? $"{progress.Message}（{percent}%）"
                : progress.Message;
    }

    public void Dispose()
    {
        ModelConfig.PropertyChanged -= OnModelConfigPropertyChanged;
        if (_vectorRebuild is not null)
        {
            _vectorRebuild.ProgressChanged -= OnVectorRebuildProgress;
        }
    }
}
