using System.Collections.ObjectModel;
using System.ComponentModel;
using AiAssistant.Application.Diagnostics;
using AiAssistant.Application.Ports;
using AiAssistant.Application.UseCases;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiAssistant.Desktop.ViewModels;

/// <summary>
/// Local diagnostics surface. Model configuration and secret administration live in their own
/// view models; this type owns snapshot formatting, MCP status and sanitized export.
/// </summary>
public sealed class DiagnosticsViewModel : ObservableObject, IUnsavedChangesSource, IDisposable
{
    /// <summary>Diagnostics is an overview, not a job history browser; keep the list scannable.</summary>
    public const int RecentJobDisplayLimit = 5;

    /// <summary>Structured logs are an at-a-glance sample; the full sanitized export carries the rest.</summary>
    public const int RecentLogDisplayLimit = 5;

    /// <summary>Capabilities arrive from a background probe; poll while it runs, not forever.</summary>
    private static readonly TimeSpan ModelProbePollInterval = TimeSpan.FromSeconds(3);

    private const int ModelProbePollLimit = 40;

    private readonly DiagnosticsUseCase _diagnostics;
    private readonly IClock _clock;
    private readonly ILocalMcpControl? _mcp;
    private readonly IUserPreferencesAdmin? _userPreferences;
    private readonly string? _exportDirectory;
    private readonly ProgressPulseController _progressPulse;
    private CancellationTokenSource? _modelProbePollCts;
    private bool _modelProbePending;
    private double _progressPulseValue;
    private string _platformName = "正在检测平台能力…";
    private string _databaseText = "尚未检查";
    private string _pipelineText = string.Empty;
    private string _retentionText = "尚未执行清理扫描";
    private string _modelText = "尚未探测本机模型";
    private string _modelEndpointsText = "尚未探测端点能力";
    private string _exportPreviewJson = string.Empty;
    private string _lastRefreshText = "尚未刷新";
    private string _errorMessage = string.Empty;
    private string _mcpStatusText = "本地 MCP 默认关闭";
    private string _mcpTokenText = "点击“显示令牌”获取本地凭据";
    private string _mcpPortStatusMessage = string.Empty;
    private string _mcpPortSourceText = "端口使用默认值 47831。";
    private bool _mcpEnabled;
    private bool _mcpLockedByEnvironment;
    private int _mcpPort = 47831;
    private int _savedMcpPort = 47831;
    private string _exportStatusText = string.Empty;
    private string _recentJobsSummary = "尚未刷新";
    private string _vectorRebuildStatus = string.Empty;
    private bool _hasVectorRebuildStatus;
    private readonly IVectorRebuildProgressSource? _vectorRebuild;
    private readonly IRuntimeResourceProbe? _resourceProbe;
    private CancellationTokenSource? _resourceCts = new();
    private string _runtimeResourceText = "正在采样本机资源…";
    private bool _hasRuntimeResource;
    private bool _isLoading;

    public DiagnosticsViewModel(
        DiagnosticsUseCase diagnostics,
        ILocalMcpControl? mcp = null,
        string? exportDirectory = null,
        IModelConfigurationAdmin? modelConfiguration = null,
        IClock? clock = null,
        IUserPreferencesAdmin? userPreferences = null,
        RuntimeDiagnosticsSummary? runtimeStatus = null,
        IPublicCloudConsentAdmin? publicCloudConsent = null,
        IModelConnectionTester? connectionTester = null,
        IVectorRebuildProgressSource? vectorRebuildProgress = null,
        IRuntimeResourceProbe? resourceProbe = null)
    {
        _vectorRebuild = vectorRebuildProgress;
        _resourceProbe = resourceProbe;
        _diagnostics = diagnostics ?? throw new ArgumentNullException(nameof(diagnostics));
        _clock = clock ?? new SystemClock();
        _mcp = mcp;
        _userPreferences = userPreferences;
        _exportDirectory = exportDirectory;
        RuntimeStatus = runtimeStatus;
        _progressPulse = new ProgressPulseController(value => ProgressPulse = value);
        ModelConfig = new ModelConfigurationEditorViewModel(modelConfiguration, publicCloudConsent, connectionTester);
        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        ReopenOnboardingCommand = new RelayCommand(() => OnboardingRequested?.Invoke(this, EventArgs.Empty));
        GeneratePreviewCommand = new AsyncRelayCommand(GenerateExportPreviewAsync);
        ExportPreviewCommand = new AsyncRelayCommand(ExportPreviewAsync);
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

        ExecuteCapabilityCommand = new RelayCommand<CapabilityAction?>(ExecuteCapabilityAction);
        if (_mcp?.GetSnapshot() is { } mcpSnapshot)
        {
            _mcpEnabled = mcpSnapshot.Enabled;
            _mcpLockedByEnvironment = mcpSnapshot.LockedByEnvironment;
            _mcpPortSourceText = FormatMcpPortSource(mcpSnapshot);
        }
        Capabilities.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasCapabilities));
        RecentJobs.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasFailedJobs));
        if (_resourceProbe is not null && _resourceCts is { } resourceCts)
        {
            _ = RunResourceSamplingAsync(resourceCts.Token);
        }
    }

    /// <summary>Read-only startup facts; null when the host did not wire them (headless tests).</summary>
    public RuntimeDiagnosticsSummary? RuntimeStatus { get; }

    public bool HasRuntimeStatus => RuntimeStatus is not null;

    public ObservableCollection<CapabilityItem> Capabilities { get; } = [];

    /// <summary>False before the first probe or when the probe returned nothing.</summary>
    public bool HasCapabilities => Capabilities.Count > 0;

    public ObservableCollection<ReportJobItem> RecentJobs { get; } = [];

    /// <summary>
    /// True when the most recent job list contains a failure. The shell shows a header badge so a
    /// failed scheduled report is visible without opening the diagnostics page.
    /// </summary>
    public bool HasFailedJobs => RecentJobs.Any(job => job.IsFailed);

    public string RecentJobsSummary
    {
        get => _recentJobsSummary;
        private set => SetProperty(ref _recentJobsSummary, value);
    }

    public ObservableCollection<DiagnosticLogItem> RecentLogs { get; } = [];

    public ModelConfigurationEditorViewModel ModelConfig { get; }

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

    /// <summary>Real CPU/RSS/data/disk sample, refreshed every five seconds while diagnostics is open.</summary>
    public string RuntimeResourceText
    {
        get => _runtimeResourceText;
        private set => SetProperty(ref _runtimeResourceText, value);
    }

    public bool HasRuntimeResource
    {
        get => _hasRuntimeResource;
        private set => SetProperty(ref _hasRuntimeResource, value);
    }

    private async Task RunResourceSamplingAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            do
            {
                try
                {
                    var sample = await _resourceProbe!.SampleAsync(ct);
                    ApplyResourceSample(sample);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    RuntimeResourceText = "资源采样暂时不可用；其他诊断项不受影响。";
                    HasRuntimeResource = true;
                    SuppressedExceptionLog.Trace("Desktop.DiagnosticsViewModel.ResourceSample", ex);
                }
            }
            while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException ex)
        {
            SuppressedExceptionLog.Trace("Desktop.DiagnosticsViewModel.ResourceSampling", ex);
        }
    }

    private void ApplyResourceSample(RuntimeResourceSnapshot sample)
    {
        void Apply()
        {
            RuntimeResourceText =
                $"CPU {sample.CpuPercent:F1}% · 内存 {FormatBytes(sample.WorkingSetBytes)} · " +
                $"数据 {FormatBytes(sample.DataDirectoryBytes)}（本次 +{FormatBytes(sample.DataDirectoryGrowthBytes)}） · " +
                $"磁盘剩余 {FormatBytes(sample.DiskFreeBytes)}";
            HasRuntimeResource = true;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            Apply();
        }
        else
        {
            Dispatcher.UIThread.Post(Apply);
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }

        if (bytes < 1024 * 1024)
        {
            return $"{bytes / 1024d:F0} KB";
        }

        if (bytes < 1024L * 1024 * 1024)
        {
            return $"{bytes / (1024d * 1024):F1} MB";
        }

        return $"{bytes / (1024d * 1024 * 1024):F2} GB";
    }

    public IAsyncRelayCommand RefreshCommand { get; }

    /// <summary>Raised by settings when the user wants to see the first-run wizard again.</summary>
    public event EventHandler? OnboardingRequested;

    public IRelayCommand ReopenOnboardingCommand { get; }

    public IAsyncRelayCommand GeneratePreviewCommand { get; }

    public IAsyncRelayCommand ExportPreviewCommand { get; }

    public IAsyncRelayCommand RevealMcpTokenCommand { get; }

    public IAsyncRelayCommand RotateMcpTokenCommand { get; }

    public IAsyncRelayCommand ToggleMcpEnabledCommand { get; }

    public IAsyncRelayCommand SaveMcpPortCommand { get; }

    public IRelayCommand<CapabilityAction?> ExecuteCapabilityCommand { get; }

    /// <summary>Raised when a capability hint asks the user to continue on the voice page.</summary>
    public event EventHandler? VoicePageRequested;

    public bool HasMcpControl => _mcp is not null;

    /// <summary>False when the host did not wire the preference admin (headless tests).</summary>
    public bool HasMcpPortSetting => _userPreferences is not null;

    /// <summary>Save-file dialog, wired by the shell after the window exists; null falls back to the export directory.</summary>
    public ISaveFilePicker? SaveFilePicker { get; set; }

    public string PlatformName
    {
        get => _platformName;
        private set => SetProperty(ref _platformName, value);
    }

    public string DatabaseText
    {
        get => _databaseText;
        private set => SetProperty(ref _databaseText, value);
    }

    public string PipelineText
    {
        get => _pipelineText;
        private set => SetProperty(ref _pipelineText, value);
    }

    public string RetentionText
    {
        get => _retentionText;
        private set => SetProperty(ref _retentionText, value);
    }

    public string ModelText
    {
        get => _modelText;
        private set => SetProperty(ref _modelText, value);
    }

    public string ModelEndpointsText
    {
        get => _modelEndpointsText;
        private set => SetProperty(ref _modelEndpointsText, value);
    }

    public string ExportPreviewJson
    {
        get => _exportPreviewJson;
        private set
        {
            if (SetProperty(ref _exportPreviewJson, value))
            {
                OnPropertyChanged(nameof(HasExportPreview));
                OnPropertyChanged(nameof(CanExportPreview));
            }
        }
    }

    public bool HasExportPreview => !string.IsNullOrEmpty(ExportPreviewJson);

    /// <summary>Only allow writing a file after the user has actually seen a generated preview.</summary>
    public bool CanExportPreview => HasExportPreview && !IsLoading;

    public string LastRefreshText
    {
        get => _lastRefreshText;
        private set => SetProperty(ref _lastRefreshText, value);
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
            }
        }
    }

    /// <summary>Model form or MCP port edited but not saved.</summary>
    public bool HasUnsavedChanges => McpPort != _savedMcpPort || ModelConfig.HasUnsavedChanges;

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

    /// <summary>Explains which source the effective port came from, replacing the old (wrong) caption.</summary>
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

    public string ExportStatusText
    {
        get => _exportStatusText;
        private set
        {
            if (SetProperty(ref _exportStatusText, value))
            {
                OnPropertyChanged(nameof(HasExportStatus));
            }
        }
    }

    public bool HasExportStatus => !string.IsNullOrEmpty(ExportStatusText);

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value))
            {
                OnPropertyChanged(nameof(CanExportPreview));
                _progressPulse.SetBusy(value);
            }
        }
    }

    /// <summary>Determinate 0..100 progress driven while busy, matching the other panels.</summary>
    public double ProgressPulse
    {
        get => _progressPulseValue;
        private set => SetProperty(ref _progressPulseValue, value);
    }

    public Task RefreshAsync() => RefreshAsync(showBusy: true);

    private async Task RefreshAsync(bool showBusy)
    {
        if (showBusy)
        {
            if (IsLoading)
            {
                return;
            }

            IsLoading = true;
        }

        ErrorMessage = string.Empty;
        try
        {
            var snapshot = await _diagnostics.GetSnapshotAsync();
            PlatformName = snapshot.PlatformName;
            DatabaseText = snapshot.DatabaseHealth.IsHealthy
                ? $"正常 · {snapshot.DatabaseHealth.EventCount} 条事件 · {snapshot.DatabaseHealth.EncryptedBlobCount} 个加密媒体"
                : "数据库健康检查未通过";
            PipelineText = $"队列 {snapshot.PipelineMetrics.QueuedDataItems} / 已保存 {snapshot.PipelineMetrics.PersistedEvents} / 控制命令 {snapshot.PipelineMetrics.ControlCommandsProcessed}";
            RetentionText = snapshot.RetentionMetrics is null
                ? "尚未执行清理扫描"
                : $"已扫描 {snapshot.RetentionMetrics.TotalSweeps} 次 · 安全擦除过期或超限媒体 {snapshot.RetentionMetrics.TotalPurgedBlobs} 个";
            ModelText = snapshot.ModelCapability is null
                ? "未配置模型网关"
                : FormatModelSummary(snapshot.ModelCapability);
            ModelEndpointsText = FormatModelEndpoints(snapshot);
            _modelProbePending = snapshot.ModelProbePending;

            DiagnosticsDisplayFormatter.Replace(
                Capabilities,
                snapshot.Capabilities.Select(capability => new CapabilityItem(
                    capability,
                    CapabilityActionResolver.Resolve(capability),
                    ExecuteCapabilityCommand)));
            DiagnosticsDisplayFormatter.Replace(
                RecentJobs,
                snapshot.RecentJobs.Take(RecentJobDisplayLimit).Select(job => new ReportJobItem(job)));
            RecentJobsSummary = snapshot.RecentJobs.Count > RecentJobDisplayLimit
                ? $"共 {snapshot.RecentJobs.Count} 条，仅显示最近 {RecentJobDisplayLimit} 条；完整记录见脱敏导出。"
                : $"共 {snapshot.RecentJobs.Count} 条。";
            DiagnosticsDisplayFormatter.Replace(
                RecentLogs,
                snapshot.RecentLogs?.Take(RecentLogDisplayLimit).Select(log => new DiagnosticLogItem(log)) ?? []);

            if (_mcp is null)
            {
                McpStatusText = "本地 MCP 未接入";
            }
            else
            {
                var mcpSnapshot = _mcp.GetSnapshot();
                McpEnabled = mcpSnapshot.Enabled;
                McpLockedByEnvironment = mcpSnapshot.LockedByEnvironment;
                McpPortSourceText = FormatMcpPortSource(mcpSnapshot);
                McpStatusText = DiagnosticsDisplayFormatter.FormatMcpStatus(mcpSnapshot);
            }
            LastRefreshText = $"最后刷新：{_clock.LocalNow:yyyy-MM-dd HH:mm:ss} · 诊断不包含正文、密钥或完整文件路径";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Core.Exceptions.AiAssistantDomainException)
        {
            ErrorMessage = "诊断读取未完成。数据库或平台能力可能不可用，请检查权限与剩余磁盘空间。";
        }
        finally
        {
            if (showBusy)
            {
                IsLoading = false;
            }
        }

        ScheduleModelProbePoll();
    }

    /// <summary>
    /// The host probes endpoints in the background, so a page opened mid-sweep re-reads the cache
    /// until results land instead of sitting on 「正在探测」 until someone presses 刷新.
    /// </summary>
    private void ScheduleModelProbePoll()
    {
        if (!_modelProbePending)
        {
            _modelProbePollCts?.Cancel();
            return;
        }

        if (_modelProbePollCts is { IsCancellationRequested: false })
        {
            return;
        }

        _modelProbePollCts?.Dispose();
        _modelProbePollCts = new CancellationTokenSource();
        _ = PollModelProbeAsync(_modelProbePollCts.Token);
    }

    private async Task PollModelProbeAsync(CancellationToken ct)
    {
        try
        {
            for (var attempt = 0; attempt < ModelProbePollLimit; attempt++)
            {
                await Task.Delay(ModelProbePollInterval, ct);
                if (IsLoading)
                {
                    continue;
                }

                await RefreshAsync(showBusy: false);
                if (!_modelProbePending)
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Disposed or a newer snapshot already ended the poll.
        }
    }

    private static string FormatModelEndpoints(SystemDiagnosticsSnapshot snapshot)
    {
        if (snapshot.ModelEndpoints is { Count: > 0 } endpoints)
        {
            return string.Join(Environment.NewLine, endpoints.Select(DiagnosticsDisplayFormatter.FormatEndpoint));
        }

        if (snapshot.ModelCapability is { } model &&
            string.IsNullOrWhiteSpace(model.ChatModel) &&
            string.IsNullOrWhiteSpace(model.EmbeddingModel))
        {
            return "尚未配置模型端点：请在下方「模型配置」选择来源并填写模型名。";
        }

        return snapshot.ModelProbePending ? "正在探测端点能力…" : "尚未探测端点能力";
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

    private static string FormatModelSummary(ModelCapabilitySnapshot model)
    {
        var hasModel = !string.IsNullOrWhiteSpace(model.ChatModel) || !string.IsNullOrWhiteSpace(model.EmbeddingModel);
        if (!hasModel)
        {
            // A fresh install ships no model; reporting "降级" plus an English probe diagnostic would
            // read as a broken endpoint instead of an unconfigured one.
            return "尚未配置模型：请在下方「模型配置」选择来源并填写模型名。";
        }

        var chat = string.IsNullOrWhiteSpace(model.ChatModel) ? "未配置" : model.ChatModel;
        var embedding = string.IsNullOrWhiteSpace(model.EmbeddingModel) ? "未配置" : model.EmbeddingModel;
        var summary = $"{(model.ChatAvailable ? "可用" : "降级")} · 对话 {chat} · 向量 {embedding}";
        return model.ChatAvailable
            ? summary
            : $"{summary} · {model.Diagnostic}";
    }

    private void ExecuteCapabilityAction(CapabilityAction? action)
    {
        switch (action?.Kind)
        {
            case CapabilityActionKind.OpenPermissionSettings:
                OpenSettingsUri(CapabilityActionResolver.SettingsUri(action.PermissionTarget));
                break;
            case CapabilityActionKind.OpenVoicePage:
                VoicePageRequested?.Invoke(this, EventArgs.Empty);
                break;
            case CapabilityActionKind.RetryDiagnostics:
                _ = RefreshCommand.ExecuteAsync(null);
                break;
        }
    }

    private static void OpenSettingsUri(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
        {
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri)
            {
                UseShellExecute = true
            });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // 无法打开系统设置时静默降级。
        }
        catch (InvalidOperationException)
        {
            // 环境缺少默认应用关联时静默降级。
        }
    }

    private async Task ExportPreviewAsync()
    {
        if (!HasExportPreview)
        {
            ErrorMessage = "请先生成脱敏导出预览。";
            return;
        }

        IsLoading = true;
        ErrorMessage = string.Empty;
        try
        {
            // Derive every format from the exact preview the user reviewed; JSON is written verbatim.
            var preview = ExportPreviewJson;
            string path;
            if (SaveFilePicker is not null)
            {
                var types = new List<SaveFileType>
                {
                    new("Markdown", "md"),
                    new("SVG 图表", "svg"),
                    new("PNG 图片", "png"),
                    new("PDF 文档", "pdf"),
                    new("JSON", "json")
                };
                var picked = await SaveFilePicker.PickSaveFileAsync(
                    $"AiAssistant-诊断导出-{_clock.LocalNow:yyyyMMdd-HHmmss}.json",
                    types);
                if (picked is null)
                {
                    ExportStatusText = "已取消保存，预览仍保留。";
                    return;
                }

                path = await _diagnostics.ExportPreviewAsAsync(
                    picked.Path,
                    preview,
                    ReportExportFormatExtensions.FromExtension(picked.Extension),
                    CancellationToken.None);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(_exportDirectory))
                {
                    ErrorMessage = "未配置导出目录。";
                    return;
                }

                var export = await _diagnostics.ExportPreviewAsync(
                    _exportDirectory,
                    preview,
                    CancellationToken.None);
                path = export.MarkdownPath;
                ExportStatusText = export.SvgPath is null
                    ? $"已导出脱敏诊断（Markdown / JSON）：{path}"
                    : $"已导出脱敏诊断（Markdown / SVG / PNG / PDF / JSON）：{path}";
                return;
            }

            ExportStatusText = $"已导出脱敏诊断：{path}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Core.Exceptions.AiAssistantDomainException)
        {
            ErrorMessage = "诊断导出失败，请检查目标目录权限。";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task GenerateExportPreviewAsync()
    {
        if (IsLoading)
        {
            return;
        }

        IsLoading = true;
        ErrorMessage = string.Empty;
        try
        {
            ExportPreviewJson = await _diagnostics.BuildSanitizedExportPreviewAsync();
            ExportStatusText = "预览已生成，确认后点击「保存为…」选择格式写盘。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Core.Exceptions.AiAssistantDomainException)
        {
            ErrorMessage = "无法生成诊断预览，请检查存储状态。";
        }
        finally
        {
            IsLoading = false;
        }
    }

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

        _modelProbePollCts?.Cancel();
        _modelProbePollCts?.Dispose();
        _modelProbePollCts = null;
        if (_resourceCts is { } resourceCts)
        {
            _resourceCts = null;
            resourceCts.Cancel();
            resourceCts.Dispose();
        }

        _progressPulse.Dispose();
    }
}
