using System.Collections.ObjectModel;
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
    private readonly IModelConnectionTester? _connectionTester;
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
    private bool _embeddingEnabled;
    private bool _useChatEndpointForEmbedding = true;
    private ModelPresetOption _selectedPreset;
    private string _embeddingBaseUrl = string.Empty;
    private string _embeddingModel = string.Empty;
    private ModelTierOption _embeddingTier = new("LocalOffline", "本机");
    private string _embeddingApiKey = string.Empty;
    private bool _clearEmbeddingApiKey;
    private string? _embeddingApiKeySecret;
    private string _modelConfigStatus = UnconfiguredStatus;
    private string _connectionTestStatus = string.Empty;
    private bool _isTestingConnection;
    private bool _isModelConfigured;
    private bool _hasPendingRestart;
    private string _savedSnapshot = string.Empty;

    public ModelConfigurationEditorViewModel(
        IModelConfigurationAdmin? modelConfiguration,
        IPublicCloudConsentAdmin? publicCloudConsent = null,
        IModelConnectionTester? connectionTester = null)
    {
        _modelConfiguration = modelConfiguration;
        _publicCloudConsent = publicCloudConsent;
        _connectionTester = connectionTester;
        _selectedPreset = PresetOptions[0];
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
            _embeddingEnabled = !string.IsNullOrWhiteSpace(view.Embedding.Model);
            _embeddingBaseUrl = view.Embedding.BaseUrl;
            _embeddingModel = view.Embedding.Model;
            _embeddingTier = TierOptions.First(option => option.Value == view.Embedding.Tier);
            _embeddingApiKeySecret = view.Embedding.ApiKeySecret;
            _useChatEndpointForEmbedding = !_embeddingEnabled || SameEndpoint(view.Chat, view.Embedding);
            _selectedPreset = FindPreset(view.Chat.Tier, view.Chat.BaseUrl);
            // The page only states what the user has to do; where the values came from (file or
            // environment) is an implementation detail nobody configuring a model cares about.
            _modelConfigStatus = view.IsConfigured ? "保存后应用会自动重启以生效。" : UnconfiguredStatus;
            _isModelConfigured = view.IsConfigured;
        }

        SaveModelConfigurationCommand = new AsyncRelayCommand(() => SaveAsync(requestRestart: true));
        SaveModelConfigurationForOnboardingCommand = new AsyncRelayCommand(() => SaveAsync(requestRestart: false));
        TestConnectionCommand = new AsyncRelayCommand(TestConnectionAsync);
        GrantPublicCloudConsentCommand = new RelayCommand(GrantPublicCloudConsent);
        RevokePublicCloudConsentCommand = new RelayCommand(RevokePublicCloudConsent);
        _publicCloudConsentStatus = BuildPublicCloudConsentStatus();
        RefreshConsentHistory();
        _savedSnapshot = Snapshot();
    }

    /// <summary>
    /// True when any editable field differs from the last loaded/saved values. The model form is the
    /// most expensive thing to retype on this page, so the shell asks before a tab switch drops it.
    /// </summary>
    public bool HasUnsavedChanges => !string.Equals(Snapshot(), _savedSnapshot, StringComparison.Ordinal);

    /// <summary>Restores every editable field to the last persisted configuration.</summary>
    public void DiscardChanges()
    {
        if (_modelConfiguration is null)
        {
            return;
        }

        var view = _modelConfiguration.Current;
        ChatBaseUrl = view.Chat.BaseUrl;
        ChatModel = view.Chat.Model;
        ChatTier = TierOptions.First(option => option.Value == view.Chat.Tier);
        ChatThink = view.Chat.Think;
        ChatThinkingLevel = ThinkingLevelOptions.FirstOrDefault(option =>
                                 option.Value == (view.Chat.ThinkingLevel ?? "low"))
                             ?? ThinkingLevelOptions[0];
        ChatApiKey = string.Empty;
        ClearChatApiKey = false;
        EmbeddingEnabled = !string.IsNullOrWhiteSpace(view.Embedding.Model);
        EmbeddingBaseUrl = view.Embedding.BaseUrl;
        EmbeddingModel = view.Embedding.Model;
        EmbeddingTier = TierOptions.First(option => option.Value == view.Embedding.Tier);
        EmbeddingApiKey = string.Empty;
        ClearEmbeddingApiKey = false;
        UseChatEndpointForEmbedding = !EmbeddingEnabled || SameEndpoint(view.Chat, view.Embedding);
        SelectedPreset = FindPreset(view.Chat.Tier, view.Chat.BaseUrl);
        IsModelConfigured = view.IsConfigured;
        _savedSnapshot = Snapshot();
        OnPropertyChanged(nameof(HasUnsavedChanges));
    }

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
        EmbeddingEnabled,
        UseChatEndpointForEmbedding,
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
        set
        {
            if (SetProperty(ref _chatBaseUrl, value))
            {
                SyncEmbeddingEndpointToChat();
            }
        }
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
                SyncEmbeddingEndpointToChat();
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

    /// <summary>
    /// Embedding is optional. Turning it off saves no embedding document and retrieval falls back
    /// to keyword search; daily reports and Q&amp;A keep working.
    /// </summary>
    public bool EmbeddingEnabled
    {
        get => _embeddingEnabled;
        set
        {
            if (!SetProperty(ref _embeddingEnabled, value))
            {
                return;
            }

            if (value)
            {
                SyncEmbeddingEndpointToChat();
            }

            OnPropertyChanged(nameof(IsEmbeddingEndpointEditable));
            OnPropertyChanged(nameof(EmbeddingEndpointSummary));
            OnPublicCloudSelectionChanged();
        }
    }

    /// <summary>When true, the embedding request uses the chat endpoint's address, tier and key.</summary>
    public bool UseChatEndpointForEmbedding
    {
        get => _useChatEndpointForEmbedding;
        set
        {
            if (!SetProperty(ref _useChatEndpointForEmbedding, value))
            {
                return;
            }

            if (value)
            {
                SyncEmbeddingEndpointToChat();
            }

            OnPropertyChanged(nameof(IsEmbeddingEndpointEditable));
            OnPropertyChanged(nameof(EmbeddingEndpointSummary));
            OnPublicCloudSelectionChanged();
        }
    }

    /// <summary>False when "same as chat" is selected; the advanced embedding fields are then hidden.</summary>
    public bool IsEmbeddingEndpointEditable => EmbeddingEnabled && !UseChatEndpointForEmbedding;

    public string EmbeddingEndpointSummary => UseChatEndpointForEmbedding
        ? $"使用对话端点：{ChatBaseUrl}（相同来源与密钥）"
        : "使用独立向量端点（可配置不同来源、地址与密钥）。";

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

    /// <summary>
    /// Quick-fill presets. A preset only writes a tier and, for local runtimes, the conventional
    /// loopback address; the model name stays empty because no runtime is installed by default.
    /// </summary>
    public IReadOnlyList<ModelPresetOption> PresetOptions { get; } =
    [
        new("自定义", "", "", "例如 gemma4:12b 或 gpt-4o-mini", "例如 http://127.0.0.1:11434 或 https://api.example.com"),
        new("Ollama（本机）", "LocalOffline", "http://127.0.0.1:11434", "例如 gemma4:12b", "Ollama 默认端口"),
        new("LM Studio（本机）", "LocalOffline", "http://127.0.0.1:1234", "例如已加载的模型名", "LM Studio 默认端口"),
        new("vLLM（本机）", "LocalOffline", "http://127.0.0.1:8000", "例如 Qwen/Qwen3-8B", "vLLM 默认端口"),
        new("OpenAI 兼容 API", "PublicCloud", "", "例如 gpt-4o-mini 或 deepseek-chat", "https://api.example.com/v1"),
        new("企业内网", "CorporateIntranet", "", "由内网模型服务提供", "https://llm.intranet.example/v1")
    ];

    public ModelPresetOption SelectedPreset
    {
        get => _selectedPreset;
        set
        {
            if (value is null || !SetProperty(ref _selectedPreset, value))
            {
                return;
            }

            OnPropertyChanged(nameof(ChatModelPlaceholder));
            OnPropertyChanged(nameof(ChatBaseUrlPlaceholder));
            if (!string.IsNullOrWhiteSpace(value.Tier))
            {
                ChatTier = TierOptions.First(option => option.Value == value.Tier);
            }

            if (!string.IsNullOrWhiteSpace(value.BaseUrl))
            {
                ChatBaseUrl = value.BaseUrl;
            }
        }
    }

    public string ChatModelPlaceholder => SelectedPreset.ModelPlaceholder;

    public string ChatBaseUrlPlaceholder => SelectedPreset.BaseUrlPlaceholder;

    public bool HasConnectionTester => _connectionTester is not null;

    public bool IsTestingConnection
    {
        get => _isTestingConnection;
        private set
        {
            if (SetProperty(ref _isTestingConnection, value))
            {
                OnPropertyChanged(nameof(CanTestConnection));
            }
        }
    }

    public bool CanTestConnection => _connectionTester is not null && !IsTestingConnection;

    public string ConnectionTestStatus
    {
        get => _connectionTestStatus;
        private set => SetProperty(ref _connectionTestStatus, value);
    }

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

    /// <summary>First-run wizard: persists the model but leaves the restart to the wizard completion.</summary>
    public IAsyncRelayCommand SaveModelConfigurationForOnboardingCommand { get; }

    /// <summary>True when a first-run save has not been applied yet; finishing the wizard restarts the app.</summary>
    public bool HasPendingRestart
    {
        get => _hasPendingRestart;
        private set => SetProperty(ref _hasPendingRestart, value);
    }

    /// <summary>Called by the shell when the automatic relaunch failed, so the page does not sit on "正在重启".</summary>
    public void ReportRestartFailure(string message) => ModelConfigStatus = message;

    public IAsyncRelayCommand TestConnectionCommand { get; }

    /// <summary>True when the form (and therefore the saved configuration after a save) targets a public endpoint.</summary>
    public bool IsPublicCloudEndpointSelected =>
        ChatTier.Value == "PublicCloud" ||
        (EmbeddingEnabled && !UseChatEndpointForEmbedding && EmbeddingTier.Value == "PublicCloud");

    public bool IsIntranetEndpointSelected =>
        ChatTier.Value == "CorporateIntranet" ||
        (EmbeddingEnabled && !UseChatEndpointForEmbedding && EmbeddingTier.Value == "CorporateIntranet");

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

    /// <summary>Newest-first grant/revoke trail shown under the consent card.</summary>
    public ObservableCollection<ConsentHistoryItem> ConsentHistory { get; } = [];

    public bool HasConsentHistory => ConsentHistory.Count > 0;

    /// <summary>Where model requests go right now; part of the minimal local data map.</summary>
    public string DataMapModelDestinationText => IsPublicCloudEndpointSelected
        ? IsPublicCloudConsentGranted
            ? "公网端点（本会话已授权）"
            : "公网端点（未授权，调用会被拒绝）"
        : IsIntranetEndpointSelected
            ? "企业内网端点"
            : "仅本机端点";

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
        OnPropertyChanged(nameof(DataMapModelDestinationText));
        PublicCloudConsentStatus = BuildPublicCloudConsentStatus();
    }

    private void RaisePublicCloudConsentChanged()
    {
        OnPropertyChanged(nameof(IsPublicCloudConsentGranted));
        OnPropertyChanged(nameof(CanGrantPublicCloudConsent));
        OnPropertyChanged(nameof(CanRevokePublicCloudConsent));
        OnPropertyChanged(nameof(DataMapModelDestinationText));
        RefreshConsentHistory();
        PublicCloudConsentStatus = BuildPublicCloudConsentStatus();
    }

    private void RefreshConsentHistory()
    {
        ConsentHistory.Clear();
        if (_publicCloudConsent is not null)
        {
            foreach (var entry in _publicCloudConsent.History)
            {
                ConsentHistory.Add(new ConsentHistoryItem(entry));
            }
        }

        OnPropertyChanged(nameof(HasConsentHistory));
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

    private static bool SameEndpoint(ModelEndpointView chat, ModelEndpointView embedding) =>
        string.Equals(chat.Tier, embedding.Tier, StringComparison.Ordinal) &&
        string.Equals(
            chat.BaseUrl.TrimEnd('/'),
            embedding.BaseUrl.TrimEnd('/'),
            StringComparison.OrdinalIgnoreCase);

    private ModelPresetOption FindPreset(string tier, string baseUrl) =>
        PresetOptions.FirstOrDefault(option =>
            !string.IsNullOrWhiteSpace(option.Tier) &&
            string.Equals(option.Tier, tier, StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(option.BaseUrl) &&
            string.Equals(
                option.BaseUrl.TrimEnd('/'),
                baseUrl.TrimEnd('/'),
                StringComparison.OrdinalIgnoreCase))
        ?? PresetOptions[0];

    private void SyncEmbeddingEndpointToChat()
    {
        if (!_useChatEndpointForEmbedding)
        {
            return;
        }

        if (!string.Equals(_embeddingBaseUrl, _chatBaseUrl, StringComparison.Ordinal))
        {
            _embeddingBaseUrl = _chatBaseUrl;
            OnPropertyChanged(nameof(EmbeddingBaseUrl));
        }

        if (_embeddingTier != _chatTier)
        {
            _embeddingTier = _chatTier;
            OnPropertyChanged(nameof(EmbeddingTier));
        }

        OnPropertyChanged(nameof(EmbeddingEndpointSummary));
    }

    /// <summary>
    /// The values the form would persist. A disabled embedding is sent as an empty model (the admin
    /// writes no embedding document); a chat-shared embedding carries the chat address and tier.
    /// </summary>
    private ModelConfigurationView BuildCandidate()
    {
        var chat = new ModelEndpointView(
            ChatBaseUrl,
            ChatModel,
            ChatTier.Value,
            ChatThink,
            ChatThinkingLevel.Value,
            _chatApiKeySecret,
            ChatApiKey,
            ClearChatApiKey);

        ModelEndpointView embedding;
        if (!EmbeddingEnabled)
        {
            embedding = new ModelEndpointView(ChatBaseUrl, string.Empty, ChatTier.Value);
        }
        else if (UseChatEndpointForEmbedding)
        {
            embedding = new ModelEndpointView(
                ChatBaseUrl,
                EmbeddingModel,
                ChatTier.Value,
                ApiKeySecret: _embeddingApiKeySecret,
                ApiKey: EmbeddingApiKey,
                ClearApiKey: ClearEmbeddingApiKey);
        }
        else
        {
            embedding = new ModelEndpointView(
                EmbeddingBaseUrl,
                EmbeddingModel,
                EmbeddingTier.Value,
                ApiKeySecret: _embeddingApiKeySecret,
                ApiKey: EmbeddingApiKey,
                ClearApiKey: ClearEmbeddingApiKey);
        }

        return new ModelConfigurationView(chat, embedding);
    }

    private async Task TestConnectionAsync()
    {
        if (_connectionTester is null)
        {
            ConnectionTestStatus = "当前环境不支持测试连接。";
            return;
        }

        if (EmbeddingEnabled && string.IsNullOrWhiteSpace(EmbeddingModel))
        {
            ConnectionTestStatus = "已启用向量检索，但向量模型名为空；请填写模型名，或关闭向量检索。";
            return;
        }

        IsTestingConnection = true;
        ConnectionTestStatus = "正在测试连接（会发送一个最小请求）…";
        try
        {
            var result = await _connectionTester.TestAsync(BuildCandidate(), CancellationToken.None);
            ConnectionTestStatus = result.Message;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or TimeoutException or System.Security.Cryptography.CryptographicException)
        {
            ConnectionTestStatus = $"测试未完成：{ex.Message}";
        }
        finally
        {
            IsTestingConnection = false;
        }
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

    private async Task SaveAsync(bool requestRestart)
    {
        if (_modelConfiguration is null)
        {
            ModelConfigStatus = "本机未启用模型配置。";
            return;
        }

        if (EmbeddingEnabled && string.IsNullOrWhiteSpace(EmbeddingModel))
        {
            ModelConfigStatus = "已启用向量检索，但向量模型名为空；请填写模型名，或关闭向量检索。";
            return;
        }

        try
        {
            await _modelConfiguration.SaveAsync(BuildCandidate(), CancellationToken.None);

            // Clear the write-only inputs and refresh the "stored secret" hints from the admin.
            ChatApiKey = string.Empty;
            EmbeddingApiKey = string.Empty;
            ClearChatApiKey = false;
            ClearEmbeddingApiKey = false;
            var current = _modelConfiguration.Current;
            _chatApiKeySecret = current.Chat.ApiKeySecret;
            _embeddingApiKeySecret = current.Embedding.ApiKeySecret;
            _embeddingEnabled = !string.IsNullOrWhiteSpace(current.Embedding.Model);
            _useChatEndpointForEmbedding = !_embeddingEnabled || SameEndpoint(current.Chat, current.Embedding);
            _selectedPreset = FindPreset(current.Chat.Tier, current.Chat.BaseUrl);
            OnPropertyChanged(nameof(ChatApiKeyHint));
            OnPropertyChanged(nameof(EmbeddingApiKeyHint));
            OnPropertyChanged(nameof(EmbeddingEnabled));
            OnPropertyChanged(nameof(UseChatEndpointForEmbedding));
            OnPropertyChanged(nameof(IsEmbeddingEndpointEditable));
            OnPropertyChanged(nameof(EmbeddingEndpointSummary));
            OnPropertyChanged(nameof(SelectedPreset));
            OnPropertyChanged(nameof(ChatModelPlaceholder));
            OnPropertyChanged(nameof(ChatBaseUrlPlaceholder));
            IsModelConfigured = current.IsConfigured;
            OnPublicCloudSelectionChanged();
            _savedSnapshot = Snapshot();
            OnPropertyChanged(nameof(HasUnsavedChanges));
            if (!requestRestart)
            {
                HasPendingRestart = true;
                ModelConfigStatus = "已保存模型配置；完成首启向导并重启应用后生效。";
                return;
            }

            HasPendingRestart = false;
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
