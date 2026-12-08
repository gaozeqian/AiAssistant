using System.Globalization;
using AiAssistant.Application.Ports;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiAssistant.Desktop.ViewModels;

/// <summary>
/// Edits the local chat/embedding endpoint configuration. Extracted from DiagnosticsViewModel so
/// model configuration state and persistence have a single owner.
/// </summary>
public sealed class ModelConfigurationEditorViewModel : ObservableObject, IUnsavedChangesSource
{
    private const string UnconfiguredStatus = "尚未配置模型：选择来源，填写接口地址与模型名后保存。";

    private readonly IModelConfigurationAdmin? _modelConfiguration;
    private readonly IPublicCloudConsentAdmin? _publicCloudConsent;
    private bool _publicCloudConsentAcknowledged;
    private string _publicCloudConsentStatus = string.Empty;
    private string _chatBaseUrl = string.Empty;
    private string _chatModel = string.Empty;
    private ModelTierOption _chatTier = new("LocalOffline", "本机");
    private bool _chatThink;
    private ModelThinkingLevelOption _chatThinkingLevel = new("low", "低");
    private string _chatApiKey = string.Empty;
    private bool _clearChatApiKey;
    private string? _chatApiKeySecret;
    private string _embeddingBaseUrl = string.Empty;
    private string _embeddingModel = string.Empty;
    private ModelTierOption _embeddingTier = new("LocalOffline", "本机");
    private string _embeddingApiKey = string.Empty;
    private bool _clearEmbeddingApiKey;
    private string? _embeddingApiKeySecret;
    private string _modelConfigStatus = UnconfiguredStatus;
    private bool _isModelConfigured;
    private string _savedSnapshot = string.Empty;

    public ModelConfigurationEditorViewModel(
        IModelConfigurationAdmin? modelConfiguration,
        IPublicCloudConsentAdmin? publicCloudConsent = null)
    {
        _modelConfiguration = modelConfiguration;
        _publicCloudConsent = publicCloudConsent;
        if (modelConfiguration is not null)
        {
            var view = modelConfiguration.Current;
            _chatBaseUrl = view.Chat.BaseUrl;
            _chatModel = view.Chat.Model;
            _chatTier = TierOptions.First(option => option.Value == view.Chat.Tier);
            _chatThink = view.Chat.Think;
            _chatThinkingLevel = ThinkingLevelOptions.FirstOrDefault(option =>
                                        option.Value == (view.Chat.ThinkingLevel ?? "low"))
                                    ?? ThinkingLevelOptions[0];
            _chatApiKeySecret = view.Chat.ApiKeySecret;
            _embeddingBaseUrl = view.Embedding.BaseUrl;
            _embeddingModel = view.Embedding.Model;
            _embeddingTier = TierOptions.First(option => option.Value == view.Embedding.Tier);
            _embeddingApiKeySecret = view.Embedding.ApiKeySecret;
            // The page only states what the user has to do; where the values came from (file or
            // environment) is an implementation detail nobody configuring a model cares about.
            _modelConfigStatus = view.IsConfigured ? "保存后应用会自动重启以生效。" : UnconfiguredStatus;
            _isModelConfigured = view.IsConfigured;
        }

        SaveModelConfigurationCommand = new AsyncRelayCommand(SaveAsync);
        GrantPublicCloudConsentCommand = new RelayCommand(GrantPublicCloudConsent);
        RevokePublicCloudConsentCommand = new RelayCommand(RevokePublicCloudConsent);
        _publicCloudConsentStatus = BuildPublicCloudConsentStatus();
        _savedSnapshot = Snapshot();
    }

    /// <summary>
    /// True when any editable field differs from the last loaded/saved values. The model form is the
    /// most expensive thing to retype on this page, so the shell asks before a tab switch drops it.
    /// </summary>
    public bool HasUnsavedChanges => !string.Equals(Snapshot(), _savedSnapshot, StringComparison.Ordinal);

    /// <summary>Any property change can affect the form, so the dirty flag is re-evaluated centrally.</summary>
    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (!string.Equals(e.PropertyName, nameof(HasUnsavedChanges), StringComparison.Ordinal))
        {
            base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(HasUnsavedChanges)));
        }
    }

    /// <summary>Ordered field dump; only equality matters, not the format.</summary>
    private string Snapshot() => string.Join(
        '\u001f',
        ChatBaseUrl,
        ChatModel,
        ChatTier.Value,
        ChatThink,
        ChatThinkingLevel.Value,
        ChatApiKey,
        ClearChatApiKey,
        EmbeddingBaseUrl,
        EmbeddingModel,
        EmbeddingTier.Value,
        EmbeddingApiKey,
        ClearEmbeddingApiKey);

    /// <summary>Raised after a successful save, so the shell can relaunch to apply the change.</summary>
    public event Action? RestartRequested;

    public bool HasModelConfiguration => _modelConfiguration is not null;

    /// <summary>
    /// Whether an endpoint and model name are already stored. A fresh install ships no model, so the
    /// shell uses this to explain the very first failed summary instead of showing a bare error.
    /// </summary>
    public bool IsModelConfigured
    {
        get => _isModelConfigured;
        private set => SetProperty(ref _isModelConfigured, value);
    }

    public string ChatBaseUrl
    {
        get => _chatBaseUrl;
        set => SetProperty(ref _chatBaseUrl, value);
    }

    public string ChatModel
    {
        get => _chatModel;
        set => SetProperty(ref _chatModel, value);
    }

    public ModelTierOption ChatTier
    {
        get => _chatTier;
        set
        {
            if (SetProperty(ref _chatTier, value))
            {
                ChatBaseUrl = SuggestBaseUrl(value.Value, ChatBaseUrl);
                OnPublicCloudSelectionChanged();
            }
        }
    }

    /// <summary>Write-only; an empty value keeps the stored secret.</summary>
    public string ChatApiKey
    {
        get => _chatApiKey;
        set => SetProperty(ref _chatApiKey, value);
    }

    public bool ClearChatApiKey
    {
        get => _clearChatApiKey;
        set => SetProperty(ref _clearChatApiKey, value);
    }

    public string ChatApiKeyHint => string.IsNullOrWhiteSpace(_chatApiKeySecret)
        ? "未保存接口密钥；公网/内网端点通常需要。"
        : $"已保存密钥「{_chatApiKeySecret}」（值不可读取）。";

    public string EmbeddingBaseUrl
    {
        get => _embeddingBaseUrl;
        set => SetProperty(ref _embeddingBaseUrl, value);
    }

    public string EmbeddingModel
    {
        get => _embeddingModel;
        set => SetProperty(ref _embeddingModel, value);
    }

    public ModelTierOption EmbeddingTier
    {
        get => _embeddingTier;
        set
        {
            if (SetProperty(ref _embeddingTier, value))
            {
                EmbeddingBaseUrl = SuggestBaseUrl(value.Value, EmbeddingBaseUrl);
                OnPublicCloudSelectionChanged();
            }
        }
    }

    /// <summary>Write-only; an empty value keeps the stored secret.</summary>
    public string EmbeddingApiKey
    {
        get => _embeddingApiKey;
        set => SetProperty(ref _embeddingApiKey, value);
    }

    public bool ClearEmbeddingApiKey
    {
        get => _clearEmbeddingApiKey;
        set => SetProperty(ref _clearEmbeddingApiKey, value);
    }

    public string EmbeddingApiKeyHint => string.IsNullOrWhiteSpace(_embeddingApiKeySecret)
        ? "未保存接口密钥；公网/内网端点通常需要。"
        : $"已保存密钥「{_embeddingApiKeySecret}」（值不可读取）。";

    public IReadOnlyList<ModelTierOption> TierOptions { get; } =
    [
        new("LocalOffline", "本机"),
        new("CorporateIntranet", "企业内网"),
        new("PublicCloud", "公网 API")
    ];

    /// <summary>Reasoning effort sent as <c>reasoning_effort</c> when 允许思考 is enabled.</summary>
    public IReadOnlyList<ModelThinkingLevelOption> ThinkingLevelOptions { get; } =
    [
        new("low", "低"),
        new("medium", "中"),
        new("high", "高")
    ];

    /// <summary>Whether the chat model may reason before answering (maps to <c>reasoning_effort</c>).</summary>
    public bool ChatThink
    {
        get => _chatThink;
        set => SetProperty(ref _chatThink, value);
    }

    public ModelThinkingLevelOption ChatThinkingLevel
    {
        get => _chatThinkingLevel;
        set => SetProperty(ref _chatThinkingLevel, value);
    }

    public string ModelConfigStatus
    {
        get => _modelConfigStatus;
        private set => SetProperty(ref _modelConfigStatus, value);
    }

    public IAsyncRelayCommand SaveModelConfigurationCommand { get; }

    /// <summary>True when the form (and therefore the saved configuration after a save) targets a public endpoint.</summary>
    public bool IsPublicCloudEndpointSelected =>
        ChatTier.Value == "PublicCloud" || EmbeddingTier.Value == "PublicCloud";

    public bool IsIntranetEndpointSelected =>
        ChatTier.Value == "CorporateIntranet" || EmbeddingTier.Value == "CorporateIntranet";

    /// <summary>False when the host did not wire consent administration (headless tests).</summary>
    public bool HasPublicCloudConsentSurface =>
        _publicCloudConsent is not null && IsPublicCloudEndpointSelected;

    /// <summary>
    /// Session-scoped consent. It is deliberately not persisted: every launch starts with public
    /// endpoints locked until the user confirms again on this page.
    /// </summary>
    public bool IsPublicCloudConsentGranted => _publicCloudConsent?.IsGranted == true;

    /// <summary>Explicit acknowledgement required before the grant command is enabled.</summary>
    public bool PublicCloudConsentAcknowledged
    {
        get => _publicCloudConsentAcknowledged;
        set
        {
            if (SetProperty(ref _publicCloudConsentAcknowledged, value))
            {
                OnPropertyChanged(nameof(CanGrantPublicCloudConsent));
            }
        }
    }

    public bool CanGrantPublicCloudConsent =>
        HasPublicCloudConsentSurface &&
        !IsPublicCloudConsentGranted &&
        PublicCloudConsentAcknowledged;

    public bool CanRevokePublicCloudConsent => IsPublicCloudConsentGranted;

    public string PublicCloudConsentStatus
    {
        get => _publicCloudConsentStatus;
        private set => SetProperty(ref _publicCloudConsentStatus, value);
    }

    public IRelayCommand GrantPublicCloudConsentCommand { get; }

    public IRelayCommand RevokePublicCloudConsentCommand { get; }

    private void GrantPublicCloudConsent()
    {
        if (_publicCloudConsent is null)
        {
            return;
        }

        if (!IsPublicCloudEndpointSelected)
        {
            PublicCloudConsentStatus = "当前没有选择公网端点，无需授权。";
            return;
        }

        if (!PublicCloudConsentAcknowledged)
        {
            PublicCloudConsentStatus = "请先勾选确认，再授予公网访问。";
            return;
        }

        _publicCloudConsent.Grant("桌面设置页：用户确认将活动文本发送到所配置的公网模型端点");
        PublicCloudConsentAcknowledged = false;
        RaisePublicCloudConsentChanged();
    }

    private void RevokePublicCloudConsent()
    {
        _publicCloudConsent?.Revoke();
        RaisePublicCloudConsentChanged();
    }

    /// <summary>Re-evaluates the consent surface after a tier edit or save.</summary>
    private void OnPublicCloudSelectionChanged()
    {
        OnPropertyChanged(nameof(IsPublicCloudEndpointSelected));
        OnPropertyChanged(nameof(IsIntranetEndpointSelected));
        OnPropertyChanged(nameof(HasPublicCloudConsentSurface));
        OnPropertyChanged(nameof(CanGrantPublicCloudConsent));
        PublicCloudConsentStatus = BuildPublicCloudConsentStatus();
    }

    private void RaisePublicCloudConsentChanged()
    {
        OnPropertyChanged(nameof(IsPublicCloudConsentGranted));
        OnPropertyChanged(nameof(CanGrantPublicCloudConsent));
        OnPropertyChanged(nameof(CanRevokePublicCloudConsent));
        PublicCloudConsentStatus = BuildPublicCloudConsentStatus();
    }

    private string BuildPublicCloudConsentStatus()
    {
        if (_publicCloudConsent is null || !IsPublicCloudEndpointSelected)
        {
            return string.Empty;
        }

        if (!_publicCloudConsent.IsGranted)
        {
            return "公网端点已选中，但本会话尚未授权；授权前所有公网模型调用（含后台向量索引）都会被拒绝。";
        }

        var confirmedAt = _publicCloudConsent.ConfirmedAtUtc;
        var time = confirmedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture)
            ?? "本会话";
        return $"已授权本会话访问公网端点（{time}）。重启应用后自动失效，需要重新授权。";
    }

    /// <summary>
    /// Switching tiers must not leave an address that the chosen tier rejects (a loopback address on
    /// a remote tier, or an https address on the local tier). The field is cleared to the placeholder
    /// instead of being filled with a runtime the user may not have installed.
    /// </summary>
    private static string SuggestBaseUrl(string tier, string current)
    {
        if (string.IsNullOrWhiteSpace(current))
        {
            return current;
        }

        var isLoopback = Uri.TryCreate(current, UriKind.Absolute, out var uri) && uri.IsLoopback;
        return tier == "LocalOffline"
            ? isLoopback ? current : string.Empty
            : isLoopback ? string.Empty : current;
    }

    private async Task SaveAsync()
    {
        if (_modelConfiguration is null)
        {
            ModelConfigStatus = "本机未启用模型配置。";
            return;
        }

        try
        {
            await _modelConfiguration.SaveAsync(
                new ModelConfigurationView(
                    new ModelEndpointView(
                        ChatBaseUrl,
                        ChatModel,
                        ChatTier.Value,
                        ChatThink,
                        ChatThinkingLevel.Value,
                        _chatApiKeySecret,
                        ChatApiKey,
                        ClearChatApiKey),
                    new ModelEndpointView(
                        EmbeddingBaseUrl,
                        EmbeddingModel,
                        EmbeddingTier.Value,
                        ApiKeySecret: _embeddingApiKeySecret,
                        ApiKey: EmbeddingApiKey,
                        ClearApiKey: ClearEmbeddingApiKey)),
                CancellationToken.None);

            // Clear the write-only inputs and refresh the "stored secret" hints from the admin.
            ChatApiKey = string.Empty;
            EmbeddingApiKey = string.Empty;
            ClearChatApiKey = false;
            ClearEmbeddingApiKey = false;
            _chatApiKeySecret = _modelConfiguration.Current.Chat.ApiKeySecret;
            _embeddingApiKeySecret = _modelConfiguration.Current.Embedding.ApiKeySecret;
            OnPropertyChanged(nameof(ChatApiKeyHint));
            OnPropertyChanged(nameof(EmbeddingApiKeyHint));
            IsModelConfigured = _modelConfiguration.Current.IsConfigured;
            OnPublicCloudSelectionChanged();
            _savedSnapshot = Snapshot();
            OnPropertyChanged(nameof(HasUnsavedChanges));
            ModelConfigStatus = IsPublicCloudEndpointSelected && !IsPublicCloudConsentGranted
                ? "已保存模型配置，正在重启应用…重启后需在设置页重新授权公网访问，否则公网调用会被拒绝。"
                : "已保存模型配置，正在重启应用…";
            RestartRequested?.Invoke();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ModelConfigStatus = ex.Message;
        }
    }
}
