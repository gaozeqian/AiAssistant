using System.Collections.ObjectModel;
using AiAssistant.Application.Diagnostics;
using AiAssistant.Application.Ports;
using AiAssistant.Core.ValueObjects;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiAssistant.Desktop.ViewModels;

/// <summary>A capability row shown on the first-run permissions step.</summary>
public sealed class OnboardingPermissionItem
{
    public OnboardingPermissionItem(
        CapabilityKind kind,
        string title,
        string summary,
        bool required,
        string statusText,
        bool isReady,
        string? hint,
        string? actionLabel,
        IRelayCommand? actionCommand)
    {
        Kind = kind;
        Title = title;
        Summary = summary;
        Required = required;
        StatusText = statusText;
        IsReady = isReady;
        Hint = hint ?? string.Empty;
        ActionLabel = actionLabel ?? string.Empty;
        ActionCommand = actionCommand;
    }

    public CapabilityKind Kind { get; }

    public string Title { get; }

    public string Summary { get; }

    public bool Required { get; }

    public string StatusText { get; }

    public bool IsReady { get; }

    public string Hint { get; }

    public string ActionLabel { get; }

    public IRelayCommand? ActionCommand { get; }

    public bool HasAction => ActionCommand is not null;

    public bool HasHint => Hint.Length > 0;

    public string ScopeLabel => Required ? "必需" : "可选";
}

/// <summary>
/// First-run wizard: permissions → model (optional) → privacy default → done. It shares the live
/// capture/model view models with the main shell, so changes made here are immediately visible and
/// saving the model in this mode defers the restart until the wizard finishes.
/// </summary>
public sealed class OnboardingViewModel : ObservableObject
{
    private const int DoneStep = 3;

    private readonly IUserPreferencesAdmin? _preferences;
    private readonly ICapabilityProvider? _capabilities;
    private readonly Func<CancellationToken, Task>? _startCapture;
    private int _currentStepIndex;
    private bool _isBusy;
    private bool _privacyAcknowledged;
    private string _statusMessage = string.Empty;

    public OnboardingViewModel(
        IUserPreferencesAdmin? preferences,
        ICapabilityProvider? capabilities,
        CaptureControlViewModel capture,
        ModelConfigurationEditorViewModel modelConfig,
        Func<CancellationToken, Task>? startCapture = null,
        ILocalModelAdvisor? modelAdvisor = null)
    {
        _preferences = preferences;
        _capabilities = capabilities;
        _startCapture = startCapture;
        Capture = capture ?? throw new ArgumentNullException(nameof(capture));
        ModelConfig = modelConfig ?? throw new ArgumentNullException(nameof(modelConfig));
        ModelAdvisor = new LocalModelAdvisorViewModel(modelAdvisor, ModelConfig);
        ModelConfig.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ModelConfigurationEditorViewModel.IsModelConfigured)
                or nameof(ModelConfigurationEditorViewModel.HasPendingRestart))
            {
                OnPropertyChanged(nameof(CompletionSummary));
            }
        };
        _currentStepIndex = MapStoredStep(State);
        if (_preferences is not null &&
            State.IsIncomplete() &&
            _preferences.Current.OnboardingStartedAtUtc is null)
        {
            _ = MarkStartedAsync();
        }

        NextCommand = new AsyncRelayCommand(NextAsync, () => !IsBusy);
        BackCommand = new RelayCommand(Back, () => CurrentStepIndex > 0 && !IsBusy);
        SkipCommand = new AsyncRelayCommand(SkipAsync, () => !IsBusy);
        FinishCommand = new AsyncRelayCommand(() => FinishAsync(openReports: false), () => !IsBusy);
        GoToReportsCommand = new AsyncRelayCommand(() => FinishAsync(openReports: true), () => !IsBusy);
        RefreshPermissionsCommand = new RelayCommand(RefreshPermissions);
        RefreshPermissions();
    }

    /// <summary>Raised after the wizard closes; the shell then hides the overlay.</summary>
    public event EventHandler<OnboardingClosedEventArgs>? CloseRequested;

    /// <summary>Raised when the persisted step changes, so the shell can refresh the incomplete hint.</summary>
    public event EventHandler? StateChanged;

    /// <summary>Raised when the wizard finishes with a model save that needs a restart to apply.</summary>
    public event EventHandler? RestartRequested;

    public CaptureControlViewModel Capture { get; }

    public ModelConfigurationEditorViewModel ModelConfig { get; }

    /// <summary>First-run hint: detect a local runtime, fill the form, never save automatically.</summary>
    public LocalModelAdvisorViewModel ModelAdvisor { get; }

    public ObservableCollection<OnboardingPermissionItem> Permissions { get; } = [];

    public IAsyncRelayCommand NextCommand { get; }

    public IRelayCommand BackCommand { get; }

    public IAsyncRelayCommand SkipCommand { get; }

    public IAsyncRelayCommand FinishCommand { get; }

    public IAsyncRelayCommand GoToReportsCommand { get; }

    public IRelayCommand RefreshPermissionsCommand { get; }

    public OnboardingState State =>
        _preferences?.Current.OnboardingState ?? OnboardingState.NotStarted;

    /// <summary>False for existing installations and after Done/Skipped.</summary>
    public bool ShouldShow => State.IsIncomplete();

    public int CurrentStepIndex
    {
        get => _currentStepIndex;
        private set
        {
            if (!SetProperty(ref _currentStepIndex, value))
            {
                return;
            }

            OnPropertyChanged(nameof(StepTitle));
            OnPropertyChanged(nameof(StepCaption));
            OnPropertyChanged(nameof(IsPermissionsStep));
            OnPropertyChanged(nameof(IsModelStep));
            OnPropertyChanged(nameof(IsPrivacyStep));
            OnPropertyChanged(nameof(IsDoneStep));
            OnPropertyChanged(nameof(IsLastStep));
            OnPropertyChanged(nameof(CanGoBack));
            OnPropertyChanged(nameof(NextButtonText));
            OnPropertyChanged(nameof(SkipButtonVisible));
            OnPropertyChanged(nameof(CompletionSummary));
            NextCommand.NotifyCanExecuteChanged();
            BackCommand.NotifyCanExecuteChanged();
            SkipCommand.NotifyCanExecuteChanged();
            FinishCommand.NotifyCanExecuteChanged();
            GoToReportsCommand.NotifyCanExecuteChanged();
        }
    }

    public bool IsPermissionsStep => CurrentStepIndex == 0;

    public bool IsModelStep => CurrentStepIndex == 1;

    public bool IsPrivacyStep => CurrentStepIndex == 2;

    public bool IsDoneStep => CurrentStepIndex == DoneStep;

    public bool IsLastStep => CurrentStepIndex == DoneStep;

    public bool CanGoBack => CurrentStepIndex > 0 && CurrentStepIndex < DoneStep;

    public bool SkipButtonVisible => CurrentStepIndex < DoneStep;

    public string NextButtonText => CurrentStepIndex switch
    {
        0 or 1 => "下一步",
        2 => "完成隐私设置",
        _ => "完成"
    };

    /// <summary>Explicit privacy acknowledgement required before capture starts.</summary>
    public bool PrivacyAcknowledged
    {
        get => _privacyAcknowledged;
        set => SetProperty(ref _privacyAcknowledged, value);
    }

    public string StepTitle => CurrentStepIndex switch
    {
        0 => "检查权限",
        1 => "选择模型（可跳过）",
        2 => "隐私默认值",
        _ => "准备就绪"
    };

    public string StepCaption => CurrentStepIndex switch
    {
        0 => "第 1 步，共 3 步 · 采集需要屏幕与辅助功能权限",
        1 => "第 2 步，共 3 步 · 安装包不带任何默认模型",
        2 => "第 3 步，共 3 步 · 数据仅保存在本机加密数据库",
        _ => "首启设置完成"
    };

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value))
            {
                return;
            }

            NextCommand.NotifyCanExecuteChanged();
            BackCommand.NotifyCanExecuteChanged();
            SkipCommand.NotifyCanExecuteChanged();
            FinishCommand.NotifyCanExecuteChanged();
            GoToReportsCommand.NotifyCanExecuteChanged();
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set
        {
            if (SetProperty(ref _statusMessage, value))
            {
                OnPropertyChanged(nameof(HasStatus));
            }
        }
    }

    public bool HasStatus => StatusMessage.Length > 0;

    public string CaptureScopeSummary => Capture.CaptureScopeSummary;

    public string BlacklistSummary
    {
        get
        {
            var count = Capture.BlacklistText
                .Split(['\r', '\n', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();
            return count == 0 ? "未设置自定义黑名单。" : $"已启用 {count} 条应用/窗口排除规则。";
        }
    }

    public string RetentionSummary { get; } = "媒体默认保留 30 天，可在「设置 → 数据与存储 → 保留与清理」中调整。";

    public string CompletionSummary => ModelConfig.HasPendingRestart
        ? "模型已保存，完成时会重启应用以生效。采集已开始。"
        : ModelConfig.IsModelConfigured
            ? "模型已配置，采集已开始。稍后可以在「日报/周报」页生成首份日报。"
            : "尚未配置模型：日报与问答会在配置后可用，可稍后在「设置 → 模型配置」完成。";

    /// <summary>Clearly labelled fictional preview; never written to the database or sent to a model.</summary>
    public string SampleReportPreview { get; } =
        "示例（虚构内容，用于说明最终形态）\n\n" +
        "概览：今天主要推进了日报审阅与项目归因，下午处理了两次评审。\n\n" +
        "关键成果：\n" +
        "• 完成日报草稿与人工备注 [E1]\n" +
        "• 修正时间线后重新生成 v2 [E2]\n\n" +
        "项目进展：\n" +
        "• AiAssistant：日报审阅闭环，约 95 分钟\n" +
        "• 客户方案：评审材料，约 40 分钟\n\n" +
        "下一步：补充项目规则并验证首报耗时 [E3]";

    /// <summary>Reopens the wizard from the first step; capture in an existing session keeps running.</summary>
    public async Task ReopenAsync()
    {
        if (_preferences is not null)
        {
            await PersistStateAsync(OnboardingState.NotStarted);
            if (_preferences.Current.OnboardingStartedAtUtc is null)
            {
                await MarkStartedAsync();
            }
        }

        CurrentStepIndex = 0;
        StatusMessage = string.Empty;
        RefreshPermissions();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Refreshes the permission list; called when the window regains focus.</summary>
    public void RefreshPermissions()
    {
        Permissions.Clear();
        if (_capabilities is null)
        {
            return;
        }

        var capabilities = _capabilities.GetCapabilities()
            .GroupBy(capability => capability.Kind)
            .ToDictionary(group => group.Key, group => group.OrderBy(item => item.Status).First());

        AddPermission(capabilities, CapabilityKind.ScreenCapture, "屏幕录制", required: true);
        var textKind = capabilities.ContainsKey(CapabilityKind.AccessibilityText)
            ? CapabilityKind.AccessibilityText
            : CapabilityKind.WindowActivity;
        AddPermission(capabilities, textKind, "辅助功能 / 窗口文本", required: true);
        AddPermission(capabilities, CapabilityKind.AudioCapture, "麦克风（语音与会议，可选）", required: false);
        AddPermission(capabilities, CapabilityKind.FileActivity, "文件活动（白名单目录）", required: false);
        OnPropertyChanged(nameof(CaptureScopeSummary));
        OnPropertyChanged(nameof(BlacklistSummary));
    }

    private void AddPermission(
        Dictionary<CapabilityKind, CapabilityState> capabilities,
        CapabilityKind kind,
        string title,
        bool required)
    {
        // FileActivity may not be emitted when no whitelist is configured; show the configured
        // scope instead of an empty row so the user knows where directory selection lives.
        capabilities.TryGetValue(kind, out var capability);
        capability ??= new CapabilityState(
            kind,
            kind == CapabilityKind.FileActivity ? CapabilityStatus.Unavailable : CapabilityStatus.PermissionRequired,
            kind == CapabilityKind.FileActivity ? "尚未配置白名单目录。" : "尚未读取到平台能力。",
            kind == CapabilityKind.FileActivity ? "可在下一步或「设置 → 采集与隐私」中添加目录。" : "请重新检查。");

        var action = CapabilityActionResolver.Resolve(capability);
        var actionLabel = action is not null && CapabilityActionResolver.IsAvailable(action)
            ? action.Label
            : string.Empty;
        IRelayCommand? actionCommand = action switch
        {
            { Kind: CapabilityActionKind.OpenPermissionSettings } =>
                new RelayCommand(() => CapabilityActionResolver.TryOpenSettings(action.PermissionTarget)),
            { Kind: CapabilityActionKind.RetryDiagnostics } =>
                new RelayCommand(RefreshPermissions),
            _ => null
        };

        Permissions.Add(new OnboardingPermissionItem(
            kind,
            title,
            capability.Summary,
            required,
            StatusText(capability.Status),
            capability.IsOperational,
            capability.RemediationHint,
            string.IsNullOrEmpty(actionLabel) ? null : actionLabel,
            actionCommand));
    }

    private static string StatusText(CapabilityStatus status) => status switch
    {
        CapabilityStatus.Supported => "可用",
        CapabilityStatus.Degraded => "降级可用",
        CapabilityStatus.PermissionRequired => "需要授权",
        CapabilityStatus.Unavailable => "不可用",
        CapabilityStatus.DisabledByPolicy => "策略禁用",
        _ => "未知"
    };

    private async Task NextAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            switch (CurrentStepIndex)
            {
                case 0:
                    await PersistStateAsync(OnboardingState.Permissions);
                    CurrentStepIndex = 1;
                    StatusMessage = string.Empty;
                    break;
                case 1:
                    await PersistStateAsync(OnboardingState.Model);
                    CurrentStepIndex = 2;
                    StatusMessage = string.Empty;
                    break;
                case 2:
                    await AcceptPrivacyAsync();
                    break;
                default:
                    // NextAsync already owns the busy guard; FinishAsync would return immediately.
                    await CompleteAsync(openReports: false);
                    break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or AiAssistant.Core.Exceptions.AiAssistantDomainException)
        {
            StatusMessage = $"这一步未保存：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task AcceptPrivacyAsync()
    {
        if (!PrivacyAcknowledged)
        {
            StatusMessage = "请先确认数据边界，再开始采集。";
            return;
        }

        await PersistStateAsync(OnboardingState.Privacy);
        await StartCaptureAsync();
        CurrentStepIndex = DoneStep;
        StatusMessage = string.Empty;
        OnPropertyChanged(nameof(CompletionSummary));
    }

    private async Task FinishAsync(bool openReports)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await CompleteAsync(openReports);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            StatusMessage = $"首启状态未保存：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task CompleteAsync(bool openReports)
    {
        await PersistStateAsync(OnboardingState.Done);
        if (_preferences is not null)
        {
            await MarkCompletedAsync();
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
        var restart = ModelConfig.HasPendingRestart;
        CloseRequested?.Invoke(this, new OnboardingClosedEventArgs(openReports));
        if (restart)
        {
            RestartRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task SkipAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await PersistStateAsync(OnboardingState.Skipped);
            if (_preferences is not null)
            {
                await MarkCompletedAsync();
            }

            await StartCaptureAsync();
            StateChanged?.Invoke(this, EventArgs.Empty);
            CloseRequested?.Invoke(this, new OnboardingClosedEventArgs(OpenReports: false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or AiAssistant.Core.Exceptions.AiAssistantDomainException)
        {
            StatusMessage = $"跳过时未能保存状态：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void Back()
    {
        if (CurrentStepIndex > 0)
        {
            CurrentStepIndex--;
            StatusMessage = string.Empty;
        }
    }

    private async Task MarkStartedAsync()
    {
        try
        {
            await _preferences!.MarkOnboardingStartedAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Funnel timestamps are best-effort; the wizard must still open.
            SuppressedExceptionLog.Trace("Desktop.OnboardingViewModel.MarkStartedAsync", ex);
        }
    }

    private async Task MarkCompletedAsync()
    {
        try
        {
            await _preferences!.MarkOnboardingCompletedAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SuppressedExceptionLog.Trace("Desktop.OnboardingViewModel.MarkCompletedAsync", ex);
        }
    }

    private async Task PersistStateAsync(OnboardingState state)
    {
        if (_preferences is not null)
        {
            await _preferences.SetOnboardingStateAsync(state, CancellationToken.None);
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task StartCaptureAsync()
    {
        if (_startCapture is not null)
        {
            await _startCapture(CancellationToken.None);
        }
    }

    private static int MapStoredStep(OnboardingState state) => state switch
    {
        OnboardingState.Permissions => 1,
        OnboardingState.Model => 2,
        OnboardingState.Privacy => DoneStep,
        _ => 0
    };
}

public sealed record OnboardingClosedEventArgs(bool OpenReports);
