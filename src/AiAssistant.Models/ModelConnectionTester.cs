using System.Diagnostics;
using System.Net;
using System.Text.Json;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace AiAssistant.Models;

/// <summary>
/// Draft-connection check for the model settings page. It resolves a stored key when the form did not
/// type a new one, sends one minimal chat request (and one embedding request when configured), and
/// returns a Chinese result suitable for direct display. A public-cloud endpoint is never contacted
/// without the session's consent.
/// </summary>
public sealed class ModelConnectionTester(
    IModelSecretResolver secretResolver,
    IPublicCloudConsentAdmin? publicCloudConsent = null,
    Func<ModelEndpointSettings, HttpClient>? clientFactory = null,
    ILogger<ModelConnectionTester>? logger = null) : IModelConnectionTester
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private readonly Func<ModelEndpointSettings, HttpClient> _clientFactory =
        clientFactory ?? ModelHttpClientFactory.Create;

    public async Task<ModelConnectionTestResult> TestAsync(
        ModelConfigurationView candidate,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var stopwatch = Stopwatch.StartNew();

        ModelEndpointTier chatTier;
        Uri chatBaseAddress;
        try
        {
            (chatTier, chatBaseAddress) = ParseEndpoint(candidate.Chat, isEmbedding: false);
        }
        catch (ArgumentException ex)
        {
            return Complete(Failed(ex.Message, stopwatch));
        }

        var embeddingEnabled = !string.IsNullOrWhiteSpace(candidate.Embedding.Model);
        ModelEndpointTier embeddingTier = chatTier;
        Uri embeddingBaseAddress = chatBaseAddress;
        if (embeddingEnabled)
        {
            try
            {
                (embeddingTier, embeddingBaseAddress) = ParseEndpoint(candidate.Embedding, isEmbedding: true);
            }
            catch (ArgumentException ex)
            {
                return Complete(Failed(ex.Message, stopwatch));
            }
        }

        var publicTier = chatTier == ModelEndpointTier.PublicCloud ||
                         (embeddingEnabled && embeddingTier == ModelEndpointTier.PublicCloud);
        if (publicTier && publicCloudConsent?.IsGranted != true)
        {
            return Complete(new ModelConnectionTestResult(
                false,
                false,
                [],
                "公网端点尚未授权：请先在「公网模型授权」中授予本次运行，再测试连接。",
                BlockedByPublicCloudConsent: true,
                stopwatch.ElapsedMilliseconds));
        }

        try
        {
            var chatKey = await ResolveKeyAsync(candidate.Chat, ct);
            var chatSettings = CreateSettings(chatTier, chatBaseAddress, chatKey);
            using var chatHttp = _clientFactory(chatSettings);
            // Construct the backend before the first request: it sets HttpClient properties
            // (timeout), which is only legal before the client is used.
            var chatBackend = new HttpModelBackend(chatHttp, CreateOptions(
                chatTier,
                chatBaseAddress,
                candidate.Chat.Model.Trim(),
                embeddingEnabled ? candidate.Embedding.Model.Trim() : string.Empty,
                chatKey));
            var models = await TryListModelsAsync(chatHttp, ct);

            await chatBackend.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "ping")],
                new ChatOptions { MaxOutputTokens = 1 },
                ct);

            if (!embeddingEnabled)
            {
                return Complete(new ModelConnectionTestResult(
                    true,
                    false,
                    models,
                    $"对话连接成功（{stopwatch.ElapsedMilliseconds} ms）。",
                    ElapsedMilliseconds: stopwatch.ElapsedMilliseconds));
            }

            // Chat succeeded; report an embedding-only failure separately instead of pretending
            // the whole endpoint is unusable.
            try
            {
                var sameEndpoint = embeddingTier == chatTier &&
                                   string.Equals(
                                       embeddingBaseAddress.ToString(),
                                       chatBaseAddress.ToString(),
                                       StringComparison.OrdinalIgnoreCase);
                var embeddingKey = !string.IsNullOrWhiteSpace(candidate.Embedding.ApiKey)
                    ? candidate.Embedding.ApiKey.Trim()
                    : sameEndpoint
                        ? chatKey
                        : await ResolveKeyAsync(candidate.Embedding, ct);

                if (sameEndpoint)
                {
                    await chatBackend.GenerateAsync(["ping"], cancellationToken: ct);
                }
                else
                {
                    using var embeddingHttp = _clientFactory(
                        CreateSettings(embeddingTier, embeddingBaseAddress, embeddingKey));
                    var embeddingBackend = new HttpModelBackend(embeddingHttp, CreateOptions(
                        embeddingTier,
                        embeddingBaseAddress,
                        candidate.Chat.Model.Trim(),
                        candidate.Embedding.Model.Trim(),
                        embeddingKey));
                    await embeddingBackend.GenerateAsync(["ping"], cancellationToken: ct);
                }

                return Complete(new ModelConnectionTestResult(
                    true,
                    true,
                    models,
                    $"对话与向量连接成功（{stopwatch.ElapsedMilliseconds} ms）。",
                    ElapsedMilliseconds: stopwatch.ElapsedMilliseconds));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return Complete(new ModelConnectionTestResult(
                    true,
                    false,
                    models,
                    $"对话连接成功，但向量连接失败：{ModelErrorMessages.ForException(ex)}",
                    ElapsedMilliseconds: stopwatch.ElapsedMilliseconds));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Complete(Failed(ModelErrorMessages.ForException(ex), stopwatch));
        }
    }

    private ModelConnectionTestResult Complete(ModelConnectionTestResult result)
    {
        // Local-only metrics: success rate and latency without addresses, model names or prompts.
        logger?.LogInformation(
            "Model connection test finished: chat={ChatAvailable}, embedding={EmbeddingsAvailable}, blocked={Blocked}, elapsedMs={ElapsedMs}.",
            result.ChatAvailable,
            result.EmbeddingsAvailable,
            result.BlockedByPublicCloudConsent,
            result.ElapsedMilliseconds);
        return result;
    }

    private async Task<string?> ResolveKeyAsync(ModelEndpointView endpoint, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(endpoint.ApiKey))
        {
            return endpoint.ApiKey.Trim();
        }

        return string.IsNullOrWhiteSpace(endpoint.ApiKeySecret)
            ? null
            : await secretResolver.ResolveAsync(endpoint.ApiKeySecret, ct);
    }

    private static (ModelEndpointTier Tier, Uri BaseAddress) ParseEndpoint(
        ModelEndpointView endpoint,
        bool isEmbedding)
    {
        var role = isEmbedding ? "向量" : "对话";
        if (string.IsNullOrWhiteSpace(endpoint.Model))
        {
            throw new ArgumentException($"{role}模型名不能为空。");
        }

        if (!Enum.TryParse<ModelEndpointTier>(endpoint.Tier, ignoreCase: false, out var tier))
        {
            throw new ArgumentException($"未知{role}模型来源 '{endpoint.Tier}'。");
        }

        if (!Uri.TryCreate(endpoint.BaseUrl, UriKind.Absolute, out var baseAddress) ||
            baseAddress.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException($"{role}模型的接口地址必须是 http/https 地址。");
        }

        if (tier == ModelEndpointTier.LocalOffline && !baseAddress.IsLoopback)
        {
            throw new ArgumentException(
                $"本机（LocalOffline）{role}端点必须使用 loopback 地址；要配置外部模型请选择「企业内网」或「公网 API」。");
        }

        return (tier, baseAddress);
    }

    private static ModelEndpointSettings CreateSettings(
        ModelEndpointTier tier,
        Uri baseAddress,
        string? apiKey) =>
        new(
            tier,
            baseAddress,
            string.Empty,
            string.Empty,
            RequestTimeout,
            apiKey,
            null,
            null,
            null,
            null,
            null,
            AllowRemoteEndpoint: tier != ModelEndpointTier.LocalOffline);

    private static ModelGatewayOptions CreateOptions(
        ModelEndpointTier tier,
        Uri baseAddress,
        string chatModel,
        string embeddingModel,
        string? apiKey) =>
        new()
        {
            BaseAddress = baseAddress,
            Tier = tier,
            ChatModel = chatModel,
            EmbeddingModel = embeddingModel,
            ApiKey = apiKey,
            RequestTimeout = RequestTimeout,
            AllowRemoteEndpoint = true
        };

    private static async Task<IReadOnlyList<string>> TryListModelsAsync(HttpClient http, CancellationToken ct)
    {
        try
        {
            using var response = await http.GetAsync("/v1/models", ct);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return [];
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var models = new List<string>();
            foreach (var item in document.RootElement.GetProperty("data").EnumerateArray())
            {
                if (item.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } value)
                {
                    models.Add(value);
                }
            }

            return models;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // The model list is optional; the minimal chat request is the real connectivity proof.
            return [];
        }
    }

    private static ModelConnectionTestResult Failed(string message, Stopwatch stopwatch) =>
        new(false, false, [], message, ElapsedMilliseconds: stopwatch.ElapsedMilliseconds);
}
