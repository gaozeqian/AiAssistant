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
/// Results are metadata-only. A usable measurement is trusted for 24 hours; an unusable one only for
/// a few minutes, because probing is a real generation and a cold local model needs longer than any
/// single request budget to load its weights. Callers read the cache and ask for a background sweep
/// instead of awaiting the network on the UI path.
/// </summary>
public sealed class ModelCapabilityProber : IModelCapabilityProber, IDisposable
{
    /// <summary>How long a set of measured capabilities is trusted.</summary>
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(24);

    /// <summary>
    /// How long an unusable result is trusted. One cold-model timeout used to be cached for a full
    /// day, so the diagnostics page kept reporting "不可用" while the model answered normally; the
    /// short window lets the next page refresh retry instead of waiting for the cache to expire.
    /// </summary>
    private static readonly TimeSpan FailureCacheTtl = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Per-request floor: a cold local model spends this much time loading weights before it answers,
    /// so a smaller configured timeout must not turn every probe into a guaranteed failure.
    /// </summary>
    private static readonly TimeSpan MinimumRequestTimeout = TimeSpan.FromSeconds(20);

    /// <summary>Per-request ceiling: one pathological endpoint must not stall the whole sweep.</summary>
    private static readonly TimeSpan MaximumRequestTimeout = TimeSpan.FromMinutes(2);

    /// <summary>Headroom on top of the summed request budgets so the last request can still finish.</summary>
    private static readonly TimeSpan SweepSlack = TimeSpan.FromSeconds(30);

    private static readonly string[] EmbeddingProbeInput = ["capability probe"];
    private readonly ModelProbeTarget[] _targets;
    private readonly ModelCapabilityCache _cache;
    private readonly Func<ModelEndpointTier, string?>? _outboundGuard;
    private readonly ILogger<ModelCapabilityProber> _logger;
    private readonly IClock _clock;
    private readonly Lock _sync = new();
    // Cancelled on dispose so a running background sweep stops instead of hitting disposed clients.
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<ModelEndpointRole, HttpClient> _clients = [];
    // Built from the requests the sweep will actually issue: a hard-coded ceiling either cut a cold
    // model off mid-load or outlived a hung endpoint.
    private readonly TimeSpan _sweepTimeout;
    private Task? _backgroundProbe;
    private bool _disposed;

    public ModelCapabilityProber(
        IReadOnlyList<ModelProbeTarget> targets,
        ModelCapabilityCache cache,
        ILogger<ModelCapabilityProber> logger,
        Func<ModelEndpointSettings, HttpClient>? clientFactory = null,
        IClock? clock = null,
        Func<ModelEndpointTier, string?>? outboundGuard = null)
    {
        // An endpoint without a model name has nothing to probe. A fresh install ships no model,
        // and probing /v1/chat/completions with an empty model would only cache a fake failure.
        _targets = targets.Where(HasProbeableModel).ToArray();
        _cache = cache;
        _logger = logger;
        _outboundGuard = outboundGuard;
        _clock = clock ?? new SystemClock();
        foreach (var target in _targets)
        {
            // Keyed by role: chat and embedding may share a tier but never an HttpClient.
            _clients[target.Role] = (clientFactory ?? ModelHttpClientFactory.Create)(target.Endpoint);
        }

        _sweepTimeout = TimeSpan.FromSeconds(
            _targets.Sum(target => RequestBudget(target.Endpoint).TotalSeconds * RequestCount(target)) +
            SweepSlack.TotalSeconds);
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
            // A blocked endpoint is reported without waiting for a sweep: the guard is local state,
            // so the diagnostics page can explain the consent requirement immediately.
            if (CreateBlockedProbe(target) is { } blocked)
            {
                results.Add(ToCapability(blocked));
                continue;
            }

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
        cts.CancelAfter(_sweepTimeout);
        try
        {
            var results = await ProbeCoreAsync(forceRefresh: false, cts.Token);
            _logger.LogInformation("Model capability probe finished for {EndpointCount} endpoint(s).", results.Count);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation(
                "Model capability probe stopped after {Timeout}; endpoints already probed stay cached.",
                _sweepTimeout);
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
            if (CreateBlockedProbe(target) is { } blocked)
            {
                // Do not cache a blocked result: after consent is granted, the next sweep must be
                // able to probe for real instead of reusing "blocked" for the failure TTL.
                results.Add(blocked);
                continue;
            }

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

    /// <summary>
    /// A measured capability set is trusted for a day, a failed one only for minutes: an endpoint that
    /// timed out while loading is very likely usable right after, and re-probing is the only way the
    /// diagnostics page leaves the "不可用" state without the user clearing the cache.
    /// </summary>
    private bool IsFresh(DetailedEndpointProbe probe) =>
        _clock.UtcNow - probe.ProbedAtUtc < (IsUsable(probe) ? CacheTtl : FailureCacheTtl);

    /// <summary>The capability the endpoint exists for; that is the flag the retry window is about.</summary>
    private static bool IsUsable(DetailedEndpointProbe probe) =>
        probe.Role == ModelEndpointRole.Embedding ? probe.EmbeddingsAvailable : probe.ChatAvailable;

    /// <summary>
    /// Returns a synthetic blocked result when the host's outbound guard rejects the target's tier.
    /// No HTTP request is built or sent, so a public endpoint is never contacted without consent.
    /// </summary>
    private DetailedEndpointProbe? CreateBlockedProbe(ModelProbeTarget target)
    {
        var reason = _outboundGuard?.Invoke(target.Endpoint.Tier);
        return reason is null
            ? null
            : new DetailedEndpointProbe(
                target.Role,
                target.Endpoint.Tier,
                target.Endpoint.BaseAddress.ToString(),
                target.Endpoint.ChatModel,
                target.Endpoint.EmbeddingModel,
                ChatAvailable: false,
                StreamingAvailable: false,
                EmbeddingsAvailable: false,
                StructuredOutputAvailable: false,
                ToolCallingAvailable: false,
                Diagnostic: reason,
                ProbedAtUtc: _clock.UtcNow);
    }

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
    /// Result of one HTTP probe: the flag plus a short reason. The reason is logged, never returned
    /// to callers, and never contains a response body, a prompt or a key.
    /// </summary>
    private readonly record struct ProbeAttempt(bool Available, string Reason)
    {
        public static ProbeAttempt Success => new(true, string.Empty);

        public static ProbeAttempt Failure(string reason) => new(false, reason);
    }

    /// <summary>
    /// Runs one probe under the endpoint's own budget. The caller's token still wins, so a cancelled
    /// sweep stops immediately, while a single slow or hung request only costs its own budget.
    /// </summary>
    private async Task<bool> RunAsync(
        ModelProbeTarget target,
        string capability,
        Func<CancellationToken, Task<ProbeAttempt>> probe,
        CancellationToken ct)
    {
        var budget = RequestBudget(target.Endpoint);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(budget);
        ProbeAttempt attempt;
        try
        {
            attempt = await probe(timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // A cold local model can outlive even its configured timeout. Keep the reason: a bare
            // false left "不可用" with nothing to tell a timeout apart from an auth failure.
            _logger.LogWarning(
                "Model capability probe {Capability} for {Role} {Tier} got no answer within {Budget}.",
                capability,
                target.Role,
                target.Endpoint.Tier,
                budget);
            return false;
        }

        if (!attempt.Available)
        {
            _logger.LogInformation(
                "Model capability probe {Capability} for {Role} {Tier} unavailable: {Reason}.",
                capability,
                target.Role,
                target.Endpoint.Tier,
                attempt.Reason);
        }

        return attempt.Available;
    }

    private async Task<DetailedEndpointProbe> ProbeEndpointAsync(ModelProbeTarget target, CancellationToken ct)
    {
        var endpoint = target.Endpoint;
        var client = _clients[target.Role];
        var isEmbeddingEndpoint = target.Role == ModelEndpointRole.Embedding;
        // Each capability is measured on its own: chaining them behind the chat flag reported
        // streaming, structured output and tools as unavailable without ever asking the endpoint.
        var chat = !isEmbeddingEndpoint &&
                   await RunAsync(target, "chat", token => TryChatAsync(client, endpoint, token), ct);
        var streaming = !isEmbeddingEndpoint &&
                        await RunAsync(target, "streaming", token => TryStreamingAsync(client, endpoint, token), ct);
        // A chat endpoint only owns a vector model in legacy layouts; otherwise the embedding
        // endpoint reports it and probing it here would just cache a 400.
        var embeddings = !string.IsNullOrWhiteSpace(endpoint.EmbeddingModel) &&
                         await RunAsync(target, "embeddings", token => TryEmbeddingsAsync(client, endpoint, token), ct);
        var structured = !isEmbeddingEndpoint &&
                         await RunAsync(target, "structured output", token => TryStructuredAsync(client, endpoint, token), ct);
        var tools = !isEmbeddingEndpoint &&
                    await RunAsync(target, "tool calling", token => TryToolsAsync(client, endpoint, token), ct);
        // Diagnostic is a short human-readable note only; the capability flags are surfaced
        // separately by the caller, so no boolean dump is duplicated here.
        var diagnostic = isEmbeddingEndpoint
            ? (embeddings ? string.Empty : "端点或向量模型不可用")
            : (chat ? string.Empty : "端点或对话模型不可用");

        _logger.LogInformation(
            "Model capability probe {Role} {Tier}: chat={Chat} streaming={Streaming} embeddings={Embeddings} json={Structured} tools={Tools} {Diagnostic}",
            target.Role,
            endpoint.Tier,
            chat,
            streaming,
            embeddings,
            structured,
            tools,
            diagnostic);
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

    private static async Task<ProbeAttempt> TryChatAsync(
        HttpClient client,
        ModelEndpointSettings endpoint,
        CancellationToken ct)
    {
        try
        {
            using var response = await client.PostAsJsonAsync(
                ChatPath,
                BuildChatPayload(endpoint, "只回复 OK", stream: false, json: false, tools: false),
                ct);
            return Classify(response, "对话请求");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ProbeAttempt.Failure(Describe(ex));
        }
    }

    private static async Task<ProbeAttempt> TryStreamingAsync(
        HttpClient client,
        ModelEndpointSettings endpoint,
        CancellationToken ct)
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
                return ProbeAttempt.Failure($"流式请求返回 HTTP {(int)response.StatusCode}");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream);
            var line = await reader.ReadLineAsync(ct);
            return string.IsNullOrWhiteSpace(line)
                ? ProbeAttempt.Failure("流式响应首行为空")
                : ProbeAttempt.Success;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ProbeAttempt.Failure(Describe(ex));
        }
    }

    private static async Task<ProbeAttempt> TryEmbeddingsAsync(
        HttpClient client,
        ModelEndpointSettings endpoint,
        CancellationToken ct)
    {
        try
        {
            using var response = await client.PostAsJsonAsync(
                EmbeddingsPath,
                new { model = endpoint.EmbeddingModel, input = EmbeddingProbeInput },
                ct);
            if (!response.IsSuccessStatusCode)
            {
                return ProbeAttempt.Failure($"向量请求返回 HTTP {(int)response.StatusCode}");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            return document.RootElement.TryGetProperty("data", out _)
                ? ProbeAttempt.Success
                : ProbeAttempt.Failure("向量响应缺少 data 字段");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ProbeAttempt.Failure(Describe(ex));
        }
    }

    private static async Task<ProbeAttempt> TryStructuredAsync(
        HttpClient client,
        ModelEndpointSettings endpoint,
        CancellationToken ct)
    {
        try
        {
            using var response = await client.PostAsJsonAsync(
                ChatPath,
                BuildChatPayload(endpoint, "只输出 JSON：{\"ok\":true}", stream: false, json: true, tools: false),
                ct);
            if (!response.IsSuccessStatusCode)
            {
                return ProbeAttempt.Failure($"结构化请求返回 HTTP {(int)response.StatusCode}");
            }

            var text = await ExtractContentAsync(response, ct);
            try
            {
                using var _ = JsonDocument.Parse(text);
            }
            catch (JsonException)
            {
                return ProbeAttempt.Failure("结构化输出不是合法 JSON");
            }

            return ProbeAttempt.Success;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ProbeAttempt.Failure(Describe(ex));
        }
    }

    private static async Task<ProbeAttempt> TryToolsAsync(
        HttpClient client,
        ModelEndpointSettings endpoint,
        CancellationToken ct)
    {
        try
        {
            using var response = await client.PostAsJsonAsync(
                ChatPath,
                BuildChatPayload(endpoint, "请调用 noop 工具。", stream: false, json: false, tools: true),
                ct);
            if (!response.IsSuccessStatusCode)
            {
                return ProbeAttempt.Failure($"工具请求返回 HTTP {(int)response.StatusCode}");
            }

            var body = await response.Content.ReadAsStringAsync(ct);
            var called = body.Contains("\"tool_calls\"", StringComparison.Ordinal) ||
                         body.Contains("\"tool_call\"", StringComparison.Ordinal);
            return called ? ProbeAttempt.Success : ProbeAttempt.Failure("响应未包含 tool_calls");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ProbeAttempt.Failure(Describe(ex));
        }
    }

    private static ProbeAttempt Classify(HttpResponseMessage response, string request) =>
        response.IsSuccessStatusCode
            ? ProbeAttempt.Success
            : ProbeAttempt.Failure($"{request}返回 HTTP {(int)response.StatusCode}");

    /// <summary>Type plus message only: probe logs never carry headers, bodies, prompts or keys.</summary>
    private static string Describe(Exception exception) =>
        $"{exception.GetType().Name}: {exception.Message}";

    /// <summary>How many requests one target issues; the sweep deadline is built from this.</summary>
    private static int RequestCount(ModelProbeTarget target) =>
        target.Role == ModelEndpointRole.Embedding
            ? 1
            : string.IsNullOrWhiteSpace(target.Endpoint.EmbeddingModel) ? 4 : 5;

    /// <summary>
    /// Per-request budget: the endpoint's configured timeout, so a cold local model gets the time the
    /// user actually granted it, bounded below by <see cref="MinimumRequestTimeout"/> (a tiny timeout
    /// must not make every probe a guaranteed failure) and above by <see cref="MaximumRequestTimeout"/>.
    /// </summary>
    private static TimeSpan RequestBudget(ModelEndpointSettings endpoint) =>
        endpoint.Timeout < MinimumRequestTimeout
            ? MinimumRequestTimeout
            : endpoint.Timeout > MaximumRequestTimeout ? MaximumRequestTimeout : endpoint.Timeout;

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
