using System.Net;
using System.Net.Sockets;
using System.Text;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Models;

namespace AiAssistant.Models.Tests;

[Trait("Category", "Unit")]
public sealed class ModelConnectionTesterTests
{
    [Fact]
    public async Task Test_ChatOnly_SucceedsWithoutEmbeddingRequest()
    {
        var handler = new EndpointHandler();
        var tester = CreateTester(handler);

        var result = await tester.TestAsync(Candidate(), CancellationToken.None);

        Assert.True(result.ChatAvailable, result.Message);
        Assert.False(result.EmbeddingsAvailable);
        Assert.Contains("对话连接成功", result.Message, StringComparison.Ordinal);
        Assert.Contains("chat-model", result.InstalledModels);
        Assert.DoesNotContain(handler.Requests, request => request.Path == "/v1/embeddings");
    }

    [Fact]
    public async Task Test_EmbeddingConfigured_ChecksBothRoles()
    {
        var handler = new EndpointHandler();
        var tester = CreateTester(handler);

        var result = await tester.TestAsync(
            Candidate(embeddingModel: "embed-model"),
            CancellationToken.None);

        Assert.True(result.ChatAvailable);
        Assert.True(result.EmbeddingsAvailable);
        Assert.Contains("对话与向量连接成功", result.Message, StringComparison.Ordinal);
        Assert.Contains(handler.Requests, request => request.Path == "/v1/embeddings");
    }

    [Fact]
    public async Task Test_EmbeddingFailure_KeepsChatSuccessVisible()
    {
        var handler = new EndpointHandler(embeddingStatus: HttpStatusCode.Unauthorized);
        var tester = CreateTester(handler);

        var result = await tester.TestAsync(
            Candidate(embeddingModel: "embed-model"),
            CancellationToken.None);

        Assert.True(result.ChatAvailable);
        Assert.False(result.EmbeddingsAvailable);
        Assert.Contains("向量连接失败", result.Message, StringComparison.Ordinal);
        Assert.Contains("鉴权失败", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Test_SameEndpointEmbedding_ReusesTheChatKey()
    {
        var handler = new EndpointHandler();
        var tester = CreateTester(handler);

        var result = await tester.TestAsync(
            Candidate(chatApiKey: "sk-shared", embeddingModel: "embed-model"),
            CancellationToken.None);

        Assert.True(result.ChatAvailable);
        Assert.True(result.EmbeddingsAvailable);
        var requests = handler.Requests.Where(request => request.Path != "/v1/models").ToArray();
        Assert.NotEmpty(requests);
        Assert.All(requests, request => Assert.Equal("Bearer sk-shared", request.Authorization));
    }

    [Fact]
    public async Task Test_Unauthorized_ReturnsActionableChineseMessage()
    {
        var tester = CreateTester(new EndpointHandler(HttpStatusCode.Unauthorized));

        var result = await tester.TestAsync(Candidate(), CancellationToken.None);

        Assert.False(result.ChatAvailable);
        Assert.Contains("鉴权失败", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("HTTP 401", result.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "模型不存在")]
    [InlineData(HttpStatusCode.TooManyRequests, "限流")]
    [InlineData(HttpStatusCode.InternalServerError, "服务异常")]
    [InlineData(HttpStatusCode.BadGateway, "服务异常")]
    public void ErrorMessages_MapHttpStatusToChinese(HttpStatusCode status, string fragment)
    {
        Assert.Contains(fragment, ModelErrorMessages.ForStatus(status), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Test_UnreachableEndpoint_ReturnsChineseConnectionMessage()
    {
        var tester = CreateTester(new EndpointHandler(unreachable: true));

        var result = await tester.TestAsync(Candidate(), CancellationToken.None);

        Assert.False(result.ChatAvailable);
        Assert.Contains("无法连接模型端点", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("HttpRequestException", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Test_PublicEndpointWithConsent_SendsRequest()
    {
        var handler = new EndpointHandler();
        var consent = new FakeConsentAdmin();
        consent.Grant("test");
        var tester = CreateTester(handler, consent);

        var result = await tester.TestAsync(
            Candidate(tier: "PublicCloud", baseUrl: "https://api.example.com/v1"),
            CancellationToken.None);

        Assert.True(result.ChatAvailable, result.Message);
        Assert.False(result.BlockedByPublicCloudConsent);
        Assert.NotEmpty(handler.Requests);
    }

    [Fact]
    public async Task Test_PublicEndpointWithoutConsent_SendsNothing()
    {
        var handler = new EndpointHandler();
        var consent = new FakeConsentAdmin();
        var tester = CreateTester(handler, consent);

        var result = await tester.TestAsync(
            Candidate(tier: "PublicCloud", baseUrl: "https://api.example.com/v1"),
            CancellationToken.None);

        Assert.False(result.ChatAvailable);
        Assert.True(result.BlockedByPublicCloudConsent);
        Assert.Contains("尚未授权", result.Message, StringComparison.Ordinal);
        Assert.Empty(handler.Requests);
    }

    private static ModelConnectionTester CreateTester(
        EndpointHandler handler,
        IPublicCloudConsentAdmin? consent = null) =>
        new(
            new FakeSecretResolver(new Dictionary<string, string>()),
            consent,
            settings => new HttpClient(handler, disposeHandler: false)
            {
                BaseAddress = settings.BaseAddress,
                Timeout = settings.Timeout
            });

    private static ModelConfigurationView Candidate(
        string tier = "LocalOffline",
        string baseUrl = "http://127.0.0.1:11434",
        string chatModel = "chat-model",
        string? chatApiKey = null,
        string embeddingModel = "") =>
        new(
            new ModelEndpointView(baseUrl, chatModel, tier, ApiKey: chatApiKey),
            new ModelEndpointView(baseUrl, embeddingModel, tier));

    private sealed class EndpointHandler(
        HttpStatusCode chatStatus = HttpStatusCode.OK,
        bool unreachable = false,
        HttpStatusCode embeddingStatus = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<(string Path, string? Authorization)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (unreachable)
            {
                throw new HttpRequestException(
                    "connection refused",
                    new SocketException((int)SocketError.ConnectionRefused));
            }

            var path = request.RequestUri!.AbsolutePath;
            Requests.Add((path, request.Headers.Authorization?.ToString()));
            return Task.FromResult(path switch
            {
                "/v1/models" => Json("""{"data":[{"id":"chat-model"},{"id":"embed-model"}]}"""),
                "/v1/embeddings" when embeddingStatus == HttpStatusCode.OK =>
                    Json("""{"data":[{"embedding":[0.1,0.2]}]}"""),
                "/v1/embeddings" => new HttpResponseMessage(embeddingStatus),
                "/v1/chat/completions" when chatStatus == HttpStatusCode.OK =>
                    Json("""{"choices":[{"message":{"content":"pong"}}]}"""),
                "/v1/chat/completions" => new HttpResponseMessage(chatStatus),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            });
        }

        private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private sealed class FakeSecretResolver(IReadOnlyDictionary<string, string> secrets) : IModelSecretResolver
    {
        public Task<string?> ResolveAsync(string reference, CancellationToken ct) =>
            Task.FromResult(secrets.TryGetValue(reference, out var value) ? value : null);
    }

    private sealed class FakeConsentAdmin : IPublicCloudConsentAdmin
    {
        private readonly List<PublicCloudConsentAuditEntry> _history = [];

        public bool IsGranted { get; private set; }

        public DateTimeOffset? ConfirmedAtUtc { get; private set; }

        public string? Confirmation { get; private set; }

        public IReadOnlyList<PublicCloudConsentAuditEntry> History => _history;

        public event EventHandler? Changed;

        public void Grant(string confirmation)
        {
            IsGranted = true;
            Confirmation = confirmation;
            ConfirmedAtUtc = new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);
            _history.Insert(0, new PublicCloudConsentAuditEntry(ConfirmedAtUtc.Value, true, confirmation));
            Changed?.Invoke(this, EventArgs.Empty);
        }

        public void Revoke()
        {
            IsGranted = false;
            Confirmation = null;
            ConfirmedAtUtc = null;
            _history.Insert(
                0,
                new PublicCloudConsentAuditEntry(
                    new DateTimeOffset(2026, 12, 8, 9, 5, 0, TimeSpan.Zero),
                    false,
                    "测试撤销"));
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}
