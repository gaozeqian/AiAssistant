using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using Microsoft.Extensions.Logging;

namespace AiAssistant.Models;

public sealed record DetailedEndpointProbe(
    ModelEndpointRole Role,
    ModelEndpointTier Tier,
    string BaseUrl,
    string ChatModel,
    string EmbeddingModel,
    bool ChatAvailable,
    bool StreamingAvailable,
    bool EmbeddingsAvailable,
    bool StructuredOutputAvailable,
    bool ToolCallingAvailable,
    string Diagnostic,
    DateTimeOffset ProbedAtUtc);

/// <summary>One endpoint to probe, tagged with the capability it serves.</summary>
public sealed record ModelProbeTarget(ModelEndpointRole Role, ModelEndpointSettings Endpoint);

public sealed class ModelCapabilityCache(string filePath) : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<IReadOnlyList<DetailedEndpointProbe>> LoadAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!File.Exists(filePath))
            {
                return [];
            }

            // Shared delete access lets a concurrent probe replace the file while it is being read:
            // the diagnostics page reads the cache exactly when a background sweep writes it.
            await using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            return await JsonSerializer.DeserializeAsync<List<DetailedEndpointProbe>>(stream, JsonOptions, ct) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(IReadOnlyList<DetailedEndpointProbe> probes, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var directory = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var temp = $"{filePath}.{Guid.NewGuid():N}.tmp";
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, probes, JsonOptions, ct);
            }

            File.Move(temp, filePath, overwrite: true);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();
}

/// <summary>
/// Active capability probing for chat, streaming, embeddings, structured JSON and tool calling.
/// Results are metadata-only and cached for 24 hours. One probe is a real generation, so a cold
/// local model needs ~10s per request: callers read the cache and ask for a background sweep
/// instead of awaiting the network on the UI path.
/// </summary>
public sealed class ModelCapabilityProber : IModelCapabilityProber, IDisposable
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(24);

    /// <summary>A single request ceiling: one hung endpoint must not consume the whole sweep.</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

    /// <summary>Sweep ceiling: five chat probes plus embeddings, cold model included.</summary>
    private static readonly TimeSpan BackgroundProbeTimeout = TimeSpan.FromMinutes(2);

    private static readonly string[] EmbeddingProbeInput = ["capability probe"];
    private readonly ModelProbeTarget[] _targets;
    private readonly ModelCapabilityCache _cache;
    private readonly ILogger<ModelCapabilityProber> _logger;
    private readonly IClock _clock;
    private readonly Lock _sync = new();
    // Cancelled on dispose so a running background sweep stops instead of hitting disposed clients.
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<ModelEndpointRole, HttpClient> _clients = [];
    private Task? _backgroundProbe;
    private bool _disposed;

    public ModelCapabilityProber(
        IReadOnlyList<ModelProbeTarget> targets,
        ModelCapabilityCache cache,
        ILogger<ModelCapabilityProber> logger,
        Func<ModelEndpointSettings, HttpClient>? clientFactory = null,
        IClock? clock = null)
    {
        // An endpoint without a model name has nothing to probe. A fresh install ships no model,
        // and probing /v1/chat/completions with an empty model would only cache a fake failure.
        _targets = targets.Where(HasProbeableModel).ToArray();
        _cache = cache;
        _logger = logger;
        _clock = clock ?? new SystemClock();
        foreach (var target in _targets)
        {
            // Keyed by role: chat and embedding may share a tier but never an HttpClient.
            _clients[target.Role] = (clientFactory ?? ModelHttpClientFactory.Create)(target.Endpoint);
        }
    }

    public int ConfiguredEndpointCount => _targets.Length;

    public bool IsProbing
    {
        get
        {
            lock (_sync)
            {
                return _backgroundProbe is { IsCompleted: false };
            }
        }
    }

    public async Task<IReadOnlyList<ModelEndpointCapability>> GetCachedAsync(CancellationToken ct)
    {
        if (_targets.Length == 0)
        {
            return [];
        }

        var cached = await _cache.LoadAsync(ct);
        var results = new List<ModelEndpointCapability>(_targets.Length);
        foreach (var target in _targets)
        {
            var match = cached.FirstOrDefault(item => IsSameEndpoint(item, target));
            if (match is not null && IsFresh(match))
            {
                results.Add(ToCapability(match));
            }
        }

        return results;
    }

    public void RequestProbe()
    {
        if (_targets.Length == 0)
        {
            return;
        }

        lock (_sync)
        {
            if (_disposed || _backgroundProbe is { IsCompleted: false })
            {
                return;
            }

            // Token is captured while the source is alive; ProbeInBackgroundAsync owns the deadline.
            var lifetimeToken = _lifetime.Token;
            _backgroundProbe = Task.Run(() => ProbeInBackgroundAsync(lifetimeToken));
        }
    }

    public async Task<IReadOnlyList<ModelEndpointCapability>> ProbeAllAsync(bool forceRefresh, CancellationToken ct)
    {
        var results = await ProbeCoreAsync(forceRefresh, ct);
        return results.Select(ToCapability).ToArray();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        // Not disposed: the running sweep still holds its token, and an unused CTS without timers
        // needs no deterministic cleanup.
        _lifetime.Cancel();
        foreach (var client in _clients.Values)
        {
            client.Dispose();
        }

        _clients.Clear();
    }

    private async Task ProbeInBackgroundAsync(CancellationToken lifetimeToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        cts.CancelAfter(BackgroundProbeTimeout);
        try
        {
            var results = await ProbeCoreAsync(forceRefresh: false, cts.Token);
            _logger.LogInformation("Model capability probe finished for {EndpointCount} endpoint(s).", results.Count);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation(
                "Model capability probe stopped after {Timeout}; endpoints already probed stay cached.",
                BackgroundProbeTimeout);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Metadata only: a probe failure must never reach the UI or the startup path.
            _logger.LogWarning(ex, "Model capability probe failed.");
        }
    }

    /// <summary>
    /// Probes every configured endpoint, reusing fresh cache entries unless <paramref name="forceRefresh"/>.
    /// Each finished endpoint is written immediately, so a cancelled or timed-out sweep keeps the work
    /// already done instead of leaving every endpoint "not probed".
    /// </summary>
    private async Task<IReadOnlyList<DetailedEndpointProbe>> ProbeCoreAsync(bool forceRefresh, CancellationToken ct)
    {
        var cached = await _cache.LoadAsync(ct);
        var entries = cached.Where(item => _targets.Any(target => IsSameEndpoint(item, target))).ToList();
        var results = new List<DetailedEndpointProbe>(_targets.Length);
        foreach (var target in _targets)
        {
            ct.ThrowIfCancellationRequested();
            var existing = forceRefresh
                ? null
                : entries.FirstOrDefault(item => IsSameEndpoint(item, target) && IsFresh(item));
            if (existing is not null)
            {
                results.Add(existing);
                continue;
            }

            var probe = await ProbeEndpointAsync(target, ct);
            results.Add(probe);
            entries.RemoveAll(item => IsSameEndpoint(item, target));
            entries.Add(probe);
            await _cache.SaveAsync(entries, ct);
        }

        // Also drops entries for endpoints that are no longer configured.
        await _cache.SaveAsync(entries, ct);
        return results;
    }

    private bool IsFresh(DetailedEndpointProbe probe) => _clock.UtcNow - probe.ProbedAtUtc < CacheTtl;

    private static bool IsSameEndpoint(DetailedEndpointProbe probe, ModelProbeTarget target) =>
        probe.Role == target.Role &&
        probe.Tier == target.Endpoint.Tier &&
        probe.ChatModel == target.Endpoint.ChatModel &&
        probe.EmbeddingModel == target.Endpoint.EmbeddingModel &&
        string.Equals(probe.BaseUrl, target.Endpoint.BaseAddress.ToString(), StringComparison.OrdinalIgnoreCase);

    private static bool HasProbeableModel(ModelProbeTarget target) =>
        !string.IsNullOrWhiteSpace(target.Role == ModelEndpointRole.Embedding
            ? target.Endpoint.EmbeddingModel
            : target.Endpoint.ChatModel);

    private static ModelEndpointCapability ToCapability(DetailedEndpointProbe probe) => new(
        probe.Role,
        probe.Tier,
        probe.BaseUrl,
        probe.ChatModel,
        probe.EmbeddingModel,
        probe.ChatAvailable,
        probe.StreamingAvailable,
        probe.EmbeddingsAvailable,
        probe.StructuredOutputAvailable,
        probe.ToolCallingAvailable,
        probe.Diagnostic,
        probe.ProbedAtUtc);

    /// <summary>
    /// Runs one probe under its own deadline. The caller's token still wins, so a cancelled sweep
    /// stops immediately, while a single slow or hung request only costs its own budget.
    /// </summary>
    private static async Task<bool> RunAsync(Func<CancellationToken, Task<bool>> probe, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);
        try
        {
            return await probe(timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task<DetailedEndpointProbe> ProbeEndpointAsync(ModelProbeTarget target, CancellationToken ct)
    {
        var endpoint = target.Endpoint;
        var client = _clients[target.Role];
        var isEmbeddingEndpoint = target.Role == ModelEndpointRole.Embedding;
        var chat = !isEmbeddingEndpoint && await RunAsync(token => TryChatAsync(client, endpoint, token), ct);
        var streaming = chat && await RunAsync(token => TryStreamingAsync(client, endpoint, token), ct);
        // A chat endpoint only owns a vector model in legacy layouts; otherwise the embedding
        // endpoint reports it and probing it here would just cache a 400.
        var embeddings = !string.IsNullOrWhiteSpace(endpoint.EmbeddingModel) &&
                         await RunAsync(token => TryEmbeddingsAsync(client, endpoint, token), ct);
        var structured = chat && await RunAsync(token => TryStructuredAsync(client, endpoint, token), ct);
        var tools = chat && await RunAsync(token => TryToolsAsync(client, endpoint, token), ct);
        // Diagnostic is a short human-readable note only; the capability flags are surfaced
        // separately by the caller, so no boolean dump is duplicated here.
        var diagnostic = isEmbeddingEndpoint
            ? (embeddings ? string.Empty : "端点或向量模型不可用")
            : (chat ? string.Empty : "端点或对话模型不可用");

        _logger.LogInformation("Model capability probe {Role} {Tier}: {Diagnostic}", target.Role, endpoint.Tier, diagnostic);
        return new DetailedEndpointProbe(
            target.Role,
            endpoint.Tier,
            endpoint.BaseAddress.ToString(),
            endpoint.ChatModel,
            endpoint.EmbeddingModel,
            chat,
            streaming,
            embeddings,
            structured,
            tools,
            diagnostic,
            _clock.UtcNow);
    }

    private static async Task<bool> TryChatAsync(HttpClient client, ModelEndpointSettings endpoint, CancellationToken ct)
    {
        try
        {
            using var response = await client.PostAsJsonAsync(
                ChatPath,
                BuildChatPayload(endpoint, "只回复 OK", stream: false, json: false, tools: false),
                ct);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task<bool> TryStreamingAsync(HttpClient client, ModelEndpointSettings endpoint, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, ChatPath)
            {
                Content = JsonContent.Create(BuildChatPayload(endpoint, "回复 OK", stream: true, json: false, tools: false))
            };
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream);
            var line = await reader.ReadLineAsync(ct);
            return !string.IsNullOrWhiteSpace(line);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task<bool> TryEmbeddingsAsync(HttpClient client, ModelEndpointSettings endpoint, CancellationToken ct)
    {
        try
        {
            using var response = await client.PostAsJsonAsync(
                EmbeddingsPath,
                new { model = endpoint.EmbeddingModel, input = EmbeddingProbeInput },
                ct);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            return document.RootElement.TryGetProperty("data", out _);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task<bool> TryStructuredAsync(HttpClient client, ModelEndpointSettings endpoint, CancellationToken ct)
    {
        try
        {
            using var response = await client.PostAsJsonAsync(
                ChatPath,
                BuildChatPayload(endpoint, "只输出 JSON：{\"ok\":true}", stream: false, json: true, tools: false),
                ct);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            var text = await ExtractContentAsync(response, ct);
            using var _ = JsonDocument.Parse(text);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task<bool> TryToolsAsync(HttpClient client, ModelEndpointSettings endpoint, CancellationToken ct)
    {
        try
        {
            using var response = await client.PostAsJsonAsync(
                ChatPath,
                BuildChatPayload(endpoint, "请调用 noop 工具。", stream: false, json: false, tools: true),
                ct);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            var body = await response.Content.ReadAsStringAsync(ct);
            return body.Contains("\"tool_calls\"", StringComparison.Ordinal) ||
                   body.Contains("\"tool_call\"", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private static JsonObject BuildChatPayload(
        ModelEndpointSettings endpoint,
        string prompt,
        bool stream,
        bool json,
        bool tools)
    {
        var payload = new JsonObject
        {
            ["model"] = endpoint.ChatModel,
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "user", ["content"] = prompt }
            },
            ["stream"] = stream
        };

        payload["max_tokens"] = 32;
        payload["temperature"] = 0;
        if (json)
        {
            payload["response_format"] = new JsonObject { ["type"] = "json_object" };
        }

        // Probe with thinking off: a 32-token smoke test must measure the API surface, not how long
        // the model reasons. Loopback runtimes get an explicit "none"; remote providers are left
        // untouched because they reject parameters they do not support.
        if (endpoint.BaseAddress.IsLoopback)
        {
            payload["reasoning_effort"] = "none";
        }

        if (tools)
        {
            payload["tools"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = "noop",
                        ["description"] = "No-op capability probe",
                        ["parameters"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }
                    }
                }
            };
        }

        return payload;
    }

    private static async Task<string> ExtractContentAsync(
        HttpResponseMessage response,
        CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return document.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? string.Empty;
    }

    private const string ChatPath = "/v1/chat/completions";
    private const string EmbeddingsPath = "/v1/embeddings";
}
