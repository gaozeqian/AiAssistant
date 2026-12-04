using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AiAssistant.Application.Policies;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using AiAssistant.LocalApi;
using AiAssistant.Testing.Common;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiAssistant.LocalApi.Tests;

/// <summary>
/// End-to-end contract for the optional browser-tab ingest route: extension-only origin, bearer token,
/// URL sanitisation, privacy rejections and de-duplication. The MCP tool surface must stay read-only.
/// </summary>
[Trait("Category", "Integration")]
public sealed class BrowserTabIngestTests
{
    private const string ExtensionOrigin = "chrome-extension://abcdefghijklmnop";

    [Fact]
    public async Task Preflight_FromExtensionOrigin_IsAcceptedWithCorsHeaders()
    {
        await using var harness = await IngestHarness.StartAsync();

        using var request = new HttpRequestMessage(HttpMethod.Options, LoopbackMcpServer.BrowserTabIngestPath);
        request.Headers.TryAddWithoutValidation("Origin", ExtensionOrigin);
        request.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "POST");
        using var response = await harness.Client.SendAsync(request, CancellationToken.None);

        Assert.Equal(204, (int)response.StatusCode);
        Assert.Equal(ExtensionOrigin, response.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Contains(
            "authorization",
            response.Headers.GetValues("Access-Control-Allow-Headers").Single(),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WebPageOrigin_IsRejectedEvenWithValidToken()
    {
        await using var harness = await IngestHarness.StartAsync();

        var response = await harness.PostAsync(
            """{"url":"https://example.com/a","title":"Example"}""",
            harness.Token,
            origin: "https://evil.example");

        Assert.Equal(403, response.Status);
        Assert.Empty(harness.Repository.Events);
    }

    [Fact]
    public async Task MissingToken_IsRejectedWith401()
    {
        await using var harness = await IngestHarness.StartAsync();

        var response = await harness.PostAsync(
            """{"url":"https://example.com/a","title":"Example"}""",
            token: null,
            origin: ExtensionOrigin);

        Assert.Equal(401, response.Status);
        Assert.Empty(harness.Repository.Events);
    }

    [Fact]
    public async Task ValidReport_StripsQueryAndFragment_AndStoresBrowserTabEvent()
    {
        await using var harness = await IngestHarness.StartAsync();

        var response = await harness.PostAsync(
            """{"url":"https://Docs.Example.com/guide/page?token=secret&q=alice@example.com#section","title":"  Guide   Page  ","browser":"chrome","audible":true}""",
            harness.Token,
            origin: ExtensionOrigin);

        Assert.Equal(202, response.Status);
        var stored = Assert.Single(harness.Repository.Events);
        Assert.Equal(SourceKind.BrowserTab, stored.Source);
        Assert.Equal("Chrome", stored.AppName);
        Assert.Equal("Guide Page", stored.WindowTitle);
        Assert.Equal("https://docs.example.com/guide/page", stored.Metadata["browser.url"]);
        Assert.Equal("docs.example.com", stored.Metadata["browser.host"]);
        Assert.Equal("true", stored.Metadata["browser.audible"]);
        Assert.Equal("browser-tab", stored.Metadata["capture.trigger"]);
        Assert.DoesNotContain("secret", stored.Metadata["browser.url"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task IncognitoTab_IsRejected()
    {
        await using var harness = await IngestHarness.StartAsync();

        var response = await harness.PostAsync(
            """{"url":"https://example.com/private","title":"Private","incognito":true}""",
            harness.Token,
            origin: ExtensionOrigin);

        Assert.Equal(200, response.Status);
        Assert.Contains("incognito-rejected", response.Body, StringComparison.Ordinal);
        Assert.Empty(harness.Repository.Events);
    }

    [Fact]
    public async Task NonHttpScheme_IsRejected()
    {
        await using var harness = await IngestHarness.StartAsync();

        var response = await harness.PostAsync(
            """{"url":"file:///C:/secrets.txt","title":"Local file"}""",
            harness.Token,
            origin: ExtensionOrigin);

        Assert.Equal(200, response.Status);
        Assert.Contains("url-scheme-rejected", response.Body, StringComparison.Ordinal);
        Assert.Empty(harness.Repository.Events);
    }

    [Fact]
    public async Task BlacklistedTitle_IsRejected()
    {
        await using var harness = await IngestHarness.StartAsync();

        var response = await harness.PostAsync(
            """{"url":"https://example.com/vault","title":"1Password - Master Vault"}""",
            harness.Token,
            origin: ExtensionOrigin);

        Assert.Equal(200, response.Status);
        Assert.Contains("blacklisted", response.Body, StringComparison.Ordinal);
        Assert.Empty(harness.Repository.Events);
    }

    [Fact]
    public async Task RepeatedReport_InsideDedupeWindow_IsStoredOnce()
    {
        await using var harness = await IngestHarness.StartAsync();
        const string payload = """{"url":"https://example.com/a","title":"A"}""";

        Assert.Equal(202, (await harness.PostAsync(payload, harness.Token, ExtensionOrigin)).Status);
        // The duplicate is acknowledged with 200 so the extension does not retry, but nothing is written.
        Assert.Equal(200, (await harness.PostAsync(payload, harness.Token, ExtensionOrigin)).Status);

        Assert.Single(harness.Repository.Events);
    }

    [Fact]
    public async Task DisabledIngest_WritesNothing()
    {
        await using var harness = await IngestHarness.StartAsync(enabled: false);

        var response = await harness.PostAsync(
            """{"url":"https://example.com/a","title":"A"}""",
            harness.Token,
            origin: ExtensionOrigin);

        Assert.Equal(200, response.Status);
        Assert.Contains("ingest-disabled", response.Body, StringComparison.Ordinal);
        Assert.Empty(harness.Repository.Events);
    }

    [Fact]
    public async Task PausedCapture_RejectsReportsWithoutWriting()
    {
        await using var harness = await IngestHarness.StartAsync(paused: true);

        var response = await harness.PostAsync(
            """{"url":"https://example.com/a","title":"A"}""",
            harness.Token,
            origin: ExtensionOrigin);

        Assert.Equal(200, response.Status);
        Assert.Contains("capture-paused", response.Body, StringComparison.Ordinal);
        Assert.Empty(harness.Repository.Events);
    }

    [Fact]
    public async Task GetMethod_IsRejectedWith405()
    {
        await using var harness = await IngestHarness.StartAsync();

        using var request = new HttpRequestMessage(HttpMethod.Get, LoopbackMcpServer.BrowserTabIngestPath);
        request.Headers.TryAddWithoutValidation("Origin", ExtensionOrigin);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.Token);
        using var response = await harness.Client.SendAsync(request, CancellationToken.None);

        Assert.Equal(405, (int)response.StatusCode);
    }

    private sealed class IngestHarness : IAsyncDisposable
    {
        private readonly LoopbackMcpServer _server;

        private IngestHarness(LoopbackMcpServer server, HttpClient client, string token, RecordingEventRepository repository)
        {
            _server = server;
            Client = client;
            Token = token;
            Repository = repository;
        }

        public HttpClient Client { get; }

        public string Token { get; }

        public RecordingEventRepository Repository { get; }

        public static async Task<IngestHarness> StartAsync(bool enabled = true, bool paused = false)
        {
            var directory = TestDirectories.Create("browser-tab-ingest");
            var tokenStore = new LocalMcpTokenStore(directory, new FakeKeyStore());
            var token = await tokenStore.GetOrCreateAsync(CancellationToken.None);
            var repository = new RecordingEventRepository();
            var clock = new SystemClock();
            var options = new BrowserTabIngestOptions { Enabled = enabled };
            var handler = new BrowserTabIngestHandler(
                repository,
                clock,
                new PrivacyBlacklistPolicy(),
                new PassThroughRedactor(),
                options,
                NullLogger<BrowserTabIngestHandler>.Instance,
                paused ? new PausedCaptureCoordinator() : null);

            var server = new LoopbackMcpServer(
                new McpServerOptions { Enabled = true, Port = 0, MaxRequestsPerMinute = 200 },
                tokenStore,
                new McpToolCatalog(new QueryableEventRepository([]), new InMemoryReportRepository(), clock),
                clock,
                NullLogger<LoopbackMcpServer>.Instance,
                handler);
            await server.StartAsync(CancellationToken.None);

            var client = new HttpClient
            {
                BaseAddress = new Uri(server.Endpoint!.Replace("/mcp", string.Empty, StringComparison.Ordinal))
            };
            return new IngestHarness(server, client, token, repository);
        }

        public async Task<IngestResponse> PostAsync(string json, string? token, string origin)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, LoopbackMcpServer.BrowserTabIngestPath)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            request.Headers.TryAddWithoutValidation("Origin", origin);
            if (token is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            using var response = await Client.SendAsync(request, CancellationToken.None);
            return new IngestResponse(
                (int)response.StatusCode,
                await response.Content.ReadAsStringAsync(CancellationToken.None));
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _server.DisposeAsync();
        }
    }

    private sealed record IngestResponse(int Status, string Body);

    private sealed class PassThroughRedactor : ITextRedactor
    {
        public TextRedaction Redact(string input) => new(input, 0);
    }

    private sealed class PausedCaptureCoordinator : ICaptureCoordinator
    {
        public bool IsPaused => true;

        public IReadOnlyList<string> BlacklistedPatterns => [];

        public event EventHandler<CapturePipelineMetrics>? MetricsUpdated
        {
            add { }
            remove { }
        }

        public CapturePipelineMetrics GetMetricsSnapshot() => new(true, 0, 0, 0, 0, 0, 0);

        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;

        public Task PauseAsync(string reason, CancellationToken ct) => Task.CompletedTask;

        public Task ResumeAsync(CancellationToken ct) => Task.CompletedTask;

        public Task SetBlacklistedPatternsAsync(IReadOnlyList<string> patterns, CancellationToken ct) => Task.CompletedTask;

        public Task SubmitSampleAsync(CapturedSample sample, CancellationToken ct) => Task.CompletedTask;

        public Task CaptureImmediateSnapshotAsync(CancellationToken ct) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RecordingEventRepository : IEventRepository
    {
        private readonly List<ActivityEvent> _events = [];
        private readonly Lock _sync = new();

        public IReadOnlyList<ActivityEvent> Events
        {
            get
            {
                lock (_sync)
                {
                    return _events.ToArray();
                }
            }
        }

        public Task AppendBatchAsync(IReadOnlyList<ActivityEvent> events, CancellationToken ct)
        {
            lock (_sync)
            {
                _events.AddRange(events);
            }

            return Task.CompletedTask;
        }

        public Task AppendWithMediaBatchAsync(IReadOnlyList<EventWithMediaWrite> items, CancellationToken ct) =>
            AppendBatchAsync(items.Select(item => item.Event).ToArray(), ct);

        public async IAsyncEnumerable<ActivityEvent> QueryAsync(
            EventQuery query,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            foreach (var item in Events.Take(query.Limit))
            {
                ct.ThrowIfCancellationRequested();
                yield return item;
            }
        }

        public Task<ActivityEvent?> GetByIdAsync(string eventId, CancellationToken ct) =>
            Task.FromResult(Events.FirstOrDefault(item => item.Id == eventId));

        public Task<IReadOnlyList<DateOnly>> ListActiveDatesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DateOnly>>(Events.Select(item => item.Timestamp.LocalDate).Distinct().ToArray());

        public Task<bool> DeleteEventAsync(string eventId, CancellationToken ct) => Task.FromResult(false);

        public Task<int> PurgeDateAsync(DateOnly localDate, CancellationToken ct) => Task.FromResult(0);
    }
}
