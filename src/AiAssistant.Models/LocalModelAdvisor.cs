using System.Text.Json;
using AiAssistant.Application.Ports;

namespace AiAssistant.Models;

/// <summary>
/// Best-effort local setup help. It probes only the conventional loopback ports and never writes
/// models.json; a user must still choose, test and save the endpoint.
/// </summary>
public sealed class LocalModelAdvisor : ILocalModelAdvisor
{
    private static readonly (string Name, string BaseUrl)[] Candidates =
    [
        ("Ollama（本机）", "http://127.0.0.1:11434"),
        ("LM Studio（本机）", "http://127.0.0.1:1234"),
        ("vLLM（本机）", "http://127.0.0.1:8000")
    ];

    private readonly string _dataDirectory;
    private readonly Func<HttpClient> _clientFactory;
    private readonly TimeSpan _timeout;

    public LocalModelAdvisor(string dataDirectory, Func<HttpClient>? clientFactory = null, TimeSpan? timeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        _dataDirectory = dataDirectory;
        _clientFactory = clientFactory ?? CreateLoopbackClient;
        _timeout = timeout ?? TimeSpan.FromSeconds(2);
    }

    public async Task<LocalModelAdvice> AdviseAsync(CancellationToken ct = default)
    {
        var runtimes = new List<LocalRuntimeInfo>();
        foreach (var candidate in Candidates)
        {
            ct.ThrowIfCancellationRequested();
            var models = await TryListModelsAsync(candidate.BaseUrl, ct);
            if (models.Count > 0)
            {
                runtimes.Add(new LocalRuntimeInfo(candidate.Name, candidate.BaseUrl, models));
            }
        }

        var memory = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        var cores = Environment.ProcessorCount;
        var diskFree = GetDataDiskFreeBytes();
        var (hint, tier) = Recommend(memory);
        var runtimeHint = runtimes.Count > 0
            ? $"已发现 {runtimes.Count} 个本机运行时；可从已安装模型中选择。"
            : "未发现本机运行时；可安装 Ollama / LM Studio，或稍后配置。";
        return new LocalModelAdvice(
            memory,
            cores,
            diskFree,
            runtimes,
            hint,
            $"{runtimeHint} 建议档位：{tier}。按内存与逻辑核数估算，未检测 GPU。");
    }

    private async Task<IReadOnlyList<string>> TryListModelsAsync(string baseUrl, CancellationToken ct)
    {
        try
        {
            using var client = _clientFactory();
            client.Timeout = _timeout;
            using var response = await client.GetAsync($"{baseUrl}/v1/models", ct);
            if (!response.IsSuccessStatusCode)
            {
                return [];
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (!document.RootElement.TryGetProperty("data", out var data) ||
                data.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var models = new List<string>();
            foreach (var item in data.EnumerateArray())
            {
                if (item.TryGetProperty("id", out var id) &&
                    id.GetString() is { Length: > 0 } model)
                {
                    models.Add(model);
                }
            }

            return models
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(model => model, StringComparer.OrdinalIgnoreCase)
                .Take(50)
                .ToArray();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // A missing runtime is the normal case, not an error worth surfacing or logging with details.
            return [];
        }
    }

    private long GetDataDiskFreeBytes()
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(_dataDirectory));
            return string.IsNullOrWhiteSpace(root)
                ? 0
                : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return 0;
        }
    }

    private static (string Hint, string Tier) Recommend(long memoryBytes)
    {
        var gigabytes = memoryBytes / (1024d * 1024d * 1024d);
        return gigabytes switch
        {
            >= 24 => ("建议 12B–14B 级别的量化模型（如 Qwen / Gemma 的 12B–14B 档）。", "12B–14B 量化"),
            >= 12 => ("建议 7B–8B 级别的量化模型（如 Qwen3-8B 或同级模型）。", "7B–8B 量化"),
            _ => ("建议 3B–4B 级别的量化模型，优先保证首报速度。", "3B–4B 量化")
        };
    }

    private static HttpClient CreateLoopbackClient() =>
        new(new SocketsHttpHandler { UseProxy = false })
        {
            Timeout = TimeSpan.FromSeconds(2)
        };
}
