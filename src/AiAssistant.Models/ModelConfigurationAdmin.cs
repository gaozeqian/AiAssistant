using System.Globalization;
using System.Text.Json;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using Microsoft.Extensions.Logging;

namespace AiAssistant.Models;

/// <summary>
/// Reads the active chat / embedding endpoint settings for the UI and persists edits back to
/// models.json schema 3. Chat and embedding are independent documents, so they may share a tier
/// while pointing at different addresses, models and keys. Only the two models in use are stored.
/// </summary>
public sealed class ModelConfigurationAdmin(
    string modelsConfigPath,
    ModelsConfiguration current,
    IModelSecretAdmin? secrets = null,
    ILogger<ModelConfigurationAdmin>? logger = null) : IModelConfigurationAdmin
{
    /// <summary>Stable secret names so re-saving a key overwrites the same encrypted entry.</summary>
    public const string ChatSecretName = "chat-endpoint-key";

    public const string EmbeddingSecretName = "embedding-endpoint-key";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _modelsConfigPath = Path.GetFullPath(modelsConfigPath);
    private ModelsConfiguration _current = current ?? throw new ArgumentNullException(nameof(current));

    public ModelConfigurationView Current
    {
        get
        {
            var fromFile = File.Exists(_modelsConfigPath);
            // An unconfigured installation keeps a placeholder address internally; showing it would
            // suggest the user had chosen a runtime (and that the app expects one there).
            var configured = _current.IsConfigured;
            return new ModelConfigurationView(
                new ModelEndpointView(
                    configured ? _current.Chat.BaseAddress.ToString() : string.Empty,
                    _current.Chat.ChatModel,
                    _current.Chat.Tier.ToString(),
                    _current.Chat.Think,
                    _current.Chat.ThinkingLevel,
                    _current.Chat.ApiKeySecret),
                new ModelEndpointView(
                    configured ? _current.Embedding.BaseAddress.ToString() : string.Empty,
                    _current.Embedding.EmbeddingModel,
                    _current.Embedding.Tier.ToString(),
                    ApiKeySecret: _current.Embedding.ApiKeySecret))
            {
                FromFile = fromFile,
                FromEnvironment = !fromFile && ModelsConfigurationLoader.HasExplicitEnvironmentConfiguration,
                IsConfigured = configured
            };
        }
    }

    public async Task SaveAsync(ModelConfigurationView update, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(update);
        // Metadata only: no addresses, model names or keys in the log.
        logger?.LogInformation("Model configuration save started.");

        var chatTier = ParseTier(update.Chat.Tier);
        ValidateEndpoint(update.Chat, chatTier, isEmbedding: false);
        var chatBaseUrl = ParseUri(update.Chat.BaseUrl).TrimEnd('/');

        // The embedding endpoint is optional: an empty model means "keyword retrieval only".
        // Its endpoint fields are ignored in that case, so the UI may hide them entirely.
        var embeddingEnabled = !string.IsNullOrWhiteSpace(update.Embedding.Model);
        var embeddingTier = embeddingEnabled ? ParseTier(update.Embedding.Tier) : chatTier;
        var embeddingBaseUrl = chatBaseUrl;
        if (embeddingEnabled)
        {
            ValidateEndpoint(update.Embedding, embeddingTier, isEmbedding: true);
            embeddingBaseUrl = ParseUri(update.Embedding.BaseUrl).TrimEnd('/');
        }

        var chatSecret = await ApplySecretAsync(
            update.Chat,
            ChatSecretName,
            _current.Chat.ApiKeySecret,
            _current.Chat.ApiKey,
            ct);

        var sameEndpoint = embeddingEnabled &&
                           embeddingTier == chatTier &&
                           string.Equals(embeddingBaseUrl, chatBaseUrl, StringComparison.OrdinalIgnoreCase);
        (string? SecretReference, string? ApiKey) embeddingSecret = (null, null);
        if (embeddingEnabled)
        {
            // Same endpoint and no embedding-specific key: reuse the chat secret instead of asking
            // the user to type the same key twice.
            embeddingSecret = sameEndpoint &&
                              !update.Embedding.ClearApiKey &&
                              string.IsNullOrWhiteSpace(update.Embedding.ApiKey)
                ? chatSecret
                : await ApplySecretAsync(
                    update.Embedding,
                    EmbeddingSecretName,
                    _current.Embedding.ApiKeySecret,
                    _current.Embedding.ApiKey,
                    ct);
        }

        var chat = _current.Chat with
        {
            Tier = chatTier,
            BaseAddress = new Uri(chatBaseUrl),
            ChatModel = update.Chat.Model.Trim(),
            EmbeddingModel = string.Empty,
            Think = update.Chat.Think,
            ThinkingLevel = string.IsNullOrWhiteSpace(update.Chat.ThinkingLevel)
                ? null
                : update.Chat.ThinkingLevel.ToLowerInvariant(),
            AllowRemoteEndpoint = chatTier != ModelEndpointTier.LocalOffline || _current.Chat.AllowRemoteEndpoint,
            ApiKey = chatSecret.ApiKey,
            ApiKeySecret = chatSecret.SecretReference
        };
        var embedding = embeddingEnabled
            ? _current.Embedding with
            {
                Tier = embeddingTier,
                BaseAddress = new Uri(embeddingBaseUrl),
                ChatModel = string.Empty,
                EmbeddingModel = update.Embedding.Model.Trim(),
                Think = false,
                ThinkingLevel = null,
                AllowRemoteEndpoint = embeddingTier != ModelEndpointTier.LocalOffline || _current.Embedding.AllowRemoteEndpoint,
                ApiKey = embeddingSecret.ApiKey,
                ApiKeySecret = embeddingSecret.SecretReference
            }
            : chat with
            {
                ChatModel = string.Empty,
                EmbeddingModel = string.Empty,
                Think = false,
                ThinkingLevel = null
            };

        var document = new ModelsFileDocument
        {
            SchemaVersion = ModelsConfigurationLoader.SupportedSchemaVersion,
            Chat = ToDocument(chat, chat.ChatModel),
            Embedding = embeddingEnabled ? ToDocument(embedding, embedding.EmbeddingModel) : null
        };

        await SaveDocumentAsync(document, ct);
        logger?.LogInformation(
            "Model configuration save succeeded (embeddingEnabled={EmbeddingEnabled}).",
            embeddingEnabled);

        // Keep the in-memory snapshot in sync so a second save in the same session starts from
        // what was just written instead of the configuration loaded at startup.
        _current = new ModelsConfiguration(
            ModelsConfigurationLoader.SupportedSchemaVersion,
            _current.Policy with
            {
                DefaultTier = chatTier,
                AllowIntranet = chatTier == ModelEndpointTier.CorporateIntranet ||
                                embeddingTier == ModelEndpointTier.CorporateIntranet,
                AllowPublicCloud = chatTier == ModelEndpointTier.PublicCloud ||
                                   embeddingTier == ModelEndpointTier.PublicCloud,
                RequirePublicCloudConsent =
                    chatTier == ModelEndpointTier.PublicCloud ||
                    embeddingTier == ModelEndpointTier.PublicCloud,
                AllowLocalFallback = false
            },
            chat,
            embedding);
    }

    private static ModelEndpointDocument ToDocument(ModelEndpointSettings settings, string model) =>
        new()
        {
            Tier = settings.Tier.ToString(),
            BaseUrl = settings.BaseAddress.ToString().TrimEnd('/'),
            Model = model,
            TimeoutSeconds = Math.Clamp((int)Math.Round(settings.Timeout.TotalSeconds), 1, 600),
            ApiKeySecret = settings.ApiKeySecret,
            ClientCertificatePath = settings.ClientCertificatePath,
            ClientCertificateKeyPath = settings.ClientCertificateKeyPath,
            ClientCertificatePasswordSecret = settings.ClientCertificatePasswordSecret,
            EnterpriseCaPath = settings.EnterpriseCaPath,
            ProxyUrl = settings.Proxy?.ToString(),
            AllowRemoteEndpoint = settings.AllowRemoteEndpoint,
            Think = settings.Think,
            ThinkingLevel = settings.ThinkingLevel
        };

    /// <summary>
    /// Stores a newly typed key in the encrypted secret store and returns the reference to persist.
    /// An empty input keeps the existing reference; <see cref="ModelEndpointView.ClearApiKey"/> removes it.
    /// </summary>
    private async Task<(string? SecretReference, string? ApiKey)> ApplySecretAsync(
        ModelEndpointView view,
        string secretName,
        string? currentReference,
        string? currentApiKey,
        CancellationToken ct)
    {
        if (view.ClearApiKey)
        {
            if (secrets is not null)
            {
                await secrets.DeleteAsync(secretName, ct);
            }

            return (null, null);
        }

        if (string.IsNullOrWhiteSpace(view.ApiKey))
        {
            return (currentReference, currentApiKey);
        }

        if (secrets is null)
        {
            throw new ModelConfigurationException("当前会话无法访问加密密钥库，接口密钥未保存。");
        }

        var value = view.ApiKey.Trim();
        await secrets.SetAsync(secretName, value, ct);
        return (secretName, value);
    }

    private static void ValidateEndpoint(ModelEndpointView view, ModelEndpointTier tier, bool isEmbedding)
    {
        if (string.IsNullOrWhiteSpace(view.Model))
        {
            throw new ModelConfigurationException($"{(isEmbedding ? "Embedding" : "对话")}模型名不能为空。");
        }

        var role = isEmbedding ? "向量" : "对话";
        if (string.IsNullOrWhiteSpace(view.BaseUrl))
        {
            throw new ModelConfigurationException($"请填写{role}模型的接口地址，例如本机运行时 http://127.0.0.1:11434。");
        }

        if (!Uri.TryCreate(view.BaseUrl, UriKind.Absolute, out var baseUri) ||
            baseUri.Scheme is not ("http" or "https"))
        {
            throw new ModelConfigurationException($"{role}模型的接口地址必须是 http/https 地址。");
        }

        if (tier == ModelEndpointTier.LocalOffline && !baseUri.IsLoopback)
        {
            throw new ModelConfigurationException(
                $"本机（LocalOffline）{(isEmbedding ? "Embedding" : "对话")}端点必须使用 loopback 地址；要配置外部模型请选择「企业内网」或「公网 API」。");
        }
    }

    private static string ParseUri(string value) =>
        new Uri(value, UriKind.Absolute).ToString().TrimEnd('/');

    private static ModelEndpointTier ParseTier(string tier) =>
        tier switch
        {
            "LocalOffline" => ModelEndpointTier.LocalOffline,
            "CorporateIntranet" => ModelEndpointTier.CorporateIntranet,
            "PublicCloud" => ModelEndpointTier.PublicCloud,
            _ => throw new ModelConfigurationException($"未知模型来源 '{tier}'。")
        };

    private async Task SaveDocumentAsync(ModelsFileDocument document, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_modelsConfigPath)!);
        var tempPath = string.Create(
            CultureInfo.InvariantCulture,
            $"{_modelsConfigPath}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, document, JsonOptions, ct);
            }

            File.Move(tempPath, _modelsConfigPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }
}
