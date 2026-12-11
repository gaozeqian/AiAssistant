using AiAssistant.Application.Diagnostics;
using AiAssistant.Application.Policies;
using AiAssistant.Application.Ports;
using AiAssistant.Application.UseCases;
using AiAssistant.Capture;
using AiAssistant.Core.Configuration;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using AiAssistant.Desktop.ViewModels;
using AiAssistant.Export;
using AiAssistant.LocalApi;
using AiAssistant.Models;
using AiAssistant.Platform.Linux;
using AiAssistant.Platform.Linux.Accessibility;
using AiAssistant.Platform.Linux.Desktop;
using AiAssistant.Platform.Linux.PipeWire;
using AiAssistant.Platform.Linux.Portal;
using AiAssistant.Platform.Linux.X11;
using AiAssistant.Platform.macOS;
using AiAssistant.Platform.macOS.Ipc;
using AiAssistant.Platform.Windows;
using AiAssistant.Processing;
using AiAssistant.Processing.Ocr;
using AiAssistant.Scheduler;
using AiAssistant.Storage;
using AiAssistant.Storage.KeyStores;
using AiAssistant.Storage.Media;
using AiAssistant.Storage.Observability;
using AiAssistant.Storage.Sqlite;
using AiAssistant.Storage.Vectors;
using AiAssistant.Summarization;
using AiAssistant.Voice;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AiAssistant.Host;

/// <summary>
/// Domain module registration: model paths, ASR/voice and report generation wiring.
/// </summary>
internal static class DomainRegistrations
{
    internal static string ResolveModelDirectory(string dataDirectory, string name, params string[] markers)
    {
        var dataPath = Path.GetFullPath(Path.Combine(dataDirectory, "models", name));
        if (HasModelMarker(dataPath, markers))
        {
            return dataPath;
        }

        var bundledPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "models", name));
        return HasModelMarker(bundledPath, markers) ? bundledPath : dataPath;
    }

    internal static string ResolveModelFile(string dataDirectory, string name, string fileName)
    {
        var dataPath = Path.GetFullPath(Path.Combine(dataDirectory, "models", name, fileName));
        if (File.Exists(dataPath))
        {
            return dataPath;
        }

        var bundledPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "models", name, fileName));
        return File.Exists(bundledPath) ? bundledPath : dataPath;
    }

    internal static bool HasModelMarker(string directory, string[] markers) =>
        markers.Length == 0
            ? Directory.Exists(directory)
            : markers.Any(marker => File.Exists(Path.Combine(directory, marker)));

    /// <summary>Whisper is opt-in for high-quality batch recognition; sherpa-onnx stays the default.</summary>
    internal static void RegisterAsrEngine(
        IServiceCollection services,
        string dataDirectory,
        string? savedEngine = null,
        string? savedWhisperModelPath = null)
    {
        var kind = AsrEngineSelection.Parse(
            savedEngine ?? Environment.GetEnvironmentVariable(AsrEngineSelection.EnvironmentVariableName));
        if (kind != AsrEngineKind.Whisper)
        {
            services.AddSingleton<IAsrEngine, SherpaOnnxAsrEngine>();
            return;
        }

        var modelPath = savedWhisperModelPath;
        if (string.IsNullOrWhiteSpace(modelPath))
        {
            modelPath = Environment.GetEnvironmentVariable(EnvironmentNames.WhisperModelPath);
        }

        if (string.IsNullOrWhiteSpace(modelPath))
        {
            modelPath = ResolveModelFile(dataDirectory, "whisper", "ggml-small.bin");
        }

        services.AddSingleton(new WhisperAsrOptions { ModelPath = Path.GetFullPath(modelPath) });
        services.AddSingleton<IAsrEngine, WhisperAsrEngine>();
    }

    /// <summary>
    /// Voice session policy: a UI-saved choice wins, then the environment variable seeds the first
    /// launch. The retention window is only the initial value; the retention page overwrites the same
    /// instance at startup and on save.
    /// </summary>
    internal static VoiceSessionOptions CreateVoiceSessionOptions(
        bool? savedWakeChime = null,
        bool? savedRecordCommandAudio = null)
    {
        return new VoiceSessionOptions
        {
            EnableWakeChime = savedWakeChime ?? ResolveWakeChimeFromEnvironment(),
            RecordCommandAudio = savedRecordCommandAudio ?? string.Equals(
                Environment.GetEnvironmentVariable(EnvironmentNames.VoiceRecordCommandAudio),
                "true",
                StringComparison.OrdinalIgnoreCase),
            // 只作首次启动初值：RetentionPolicyApplier 启动时会用 retention.json（或环境变量回退）覆盖。
            CommandAudioRetention = TimeSpan.FromDays(ParseBoundedInt(
                Environment.GetEnvironmentVariable(EnvironmentNames.VoiceAudioRetentionDays),
                7,
                1,
                365))
        };
    }

    /// <summary>
    /// The positive <c>AIASSISTANT_VOICE_WAKE_CHIME</c> wins; the negated legacy name is only read when
    /// the positive one is unset, so existing deployments keep working during the deprecation window.
    /// </summary>
    internal static bool ResolveWakeChimeFromEnvironment()
    {
        var positive = Environment.GetEnvironmentVariable(EnvironmentNames.VoiceWakeChime);
        if (!string.IsNullOrWhiteSpace(positive))
        {
            return string.Equals(positive.Trim(), "true", StringComparison.OrdinalIgnoreCase);
        }

        return !string.Equals(
            Environment.GetEnvironmentVariable(EnvironmentNames.VoiceDisableChime),
            "true",
            StringComparison.OrdinalIgnoreCase);
    }

    internal static void RegisterVoice(
        IServiceCollection services,
        string dataDirectory,
        IClock clock,
        VoiceSessionOptions sessionOptions)
    {
        ArgumentNullException.ThrowIfNull(sessionOptions);
        var modelDirectory = Environment.GetEnvironmentVariable(EnvironmentNames.SherpaModelDir);
        if (string.IsNullOrWhiteSpace(modelDirectory))
        {
            modelDirectory = ResolveModelDirectory(
                dataDirectory,
                "sherpa",
                Path.Combine("kws", "encoder.onnx"),
                "model.int8.onnx",
                Path.Combine("tts", "model.onnx"),
                "silero_vad.onnx");
        }

        // Fall back to the tuned defaults declared on SherpaVoiceOptions so the two cannot drift.
        var voiceDefaults = new SherpaVoiceOptions();
        var voiceOptions = new SherpaVoiceOptions
        {
            ModelDirectory = Path.GetFullPath(modelDirectory),
            KeywordsScore = ReadFloatEnvironment(EnvironmentNames.KwsScore, voiceDefaults.KeywordsScore, 0.1f, 10f),
            KeywordsThreshold = ReadFloatEnvironment(EnvironmentNames.KwsThreshold, voiceDefaults.KeywordsThreshold, 0.01f, 0.99f)
        };
        var navigation = new VoiceNavigationHub();
        services.AddSingleton(voiceOptions);
        services.AddSingleton(sessionOptions);
        services.AddSingleton(navigation);
        services.AddSingleton<IVoiceViewNavigator>(navigation);
        services.AddSingleton<IWakeWordDetector, SherpaOnnxWakeWordDetector>();
        services.AddSingleton<ITtsService, SherpaOnnxTtsService>();
        services.AddSingleton<IVoiceCommandLog, SqliteVoiceCommandLog>();
        services.AddSingleton<ICommandAudioPlayer, CommandAudioPlayer>();
        services.AddSingleton<VoiceCommandRouter>();
        services.AddSingleton<IVoiceSession>(provider => new VoiceSessionController(
            provider.GetRequiredService<IAudioHub>(),
            provider.GetRequiredService<IWakeWordDetector>(),
            provider.GetRequiredService<IAsrEngine>(),
            provider.GetRequiredService<ITtsService>(),
            provider.GetRequiredService<IAudioPlayback>(),
            provider.GetRequiredService<VoiceCommandRouter>(),
            provider.GetRequiredService<IVoiceCommandLog>(),
            clock,
            sessionOptions,
            provider.GetRequiredService<ILogger<VoiceSessionController>>(),
            provider.GetRequiredService<IMediaStore>(),
            provider.GetService<ICaptureCoordinator>()));
    }

    internal static void RegisterReports(
        IServiceCollection services,
        ModelsConfiguration configuration,
        string dataDirectory,
        IClock clock,
        IReadOnlyList<PublicCloudConsentAuditEntry>? consentHistory = null)
    {
        var auditSink = new InMemoryModelAuditSink();
        var redactor = new SensitiveDataRedactor();
        // History is metadata about grants/revokes; the consent itself stays session-scoped.
        var consent = new PublicCloudConsentGate(clock, consentHistory);
        // Non-interactive runs cannot click the desktop consent card. Setting this variable is a
        // deliberate, per-process consent; it is never written to preferences.
        if (string.Equals(
                Environment.GetEnvironmentVariable(EnvironmentNames.PublicCloudConsent)?.Trim(),
                "true",
                StringComparison.OrdinalIgnoreCase))
        {
            consent.Grant("环境变量 AIASSISTANT_PUBLIC_CLOUD_CONSENT=true（非交互运行）");
        }

        services.AddSingleton(configuration.Policy);
        services.AddSingleton(consent);
        services.AddSingleton<IPublicCloudConsentAdmin>(consent);
        services.AddSingleton<IModelAuditSink>(auditSink);
        services.AddSingleton<ITextRedactor>(redactor);

        // Chat endpoint: a single active model, so the tier router holds exactly one gateway.
        var chatClient = ModelHttpClientFactory.Create(configuration.Chat);
        services.AddSingleton(chatClient);
        var chatBackend = new HttpModelBackend(chatClient, new ModelGatewayOptions
        {
            BaseAddress = configuration.Chat.BaseAddress,
            ChatModel = configuration.Chat.ChatModel,
            EmbeddingModel = configuration.Chat.EmbeddingModel,
            Think = configuration.Chat.Think,
            ThinkingLevel = configuration.Chat.ThinkingLevel,
            ApiKey = configuration.Chat.ApiKey,
            RequestTimeout = configuration.Chat.Timeout,
            AllowRemoteEndpoint = true
        });
        services.AddSingleton(chatBackend);
        var chatEndpointGateway = new EndpointModelGateway(
            chatBackend,
            configuration.Chat,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<EndpointModelGateway>.Instance);
        var chatRouter = new TierRoutingModelGateway(
            new Dictionary<ModelEndpointTier, IModelGateway> { [configuration.Chat.Tier] = chatEndpointGateway },
            configuration.Policy);
        var chatGateway = new AuditedModelGateway(
            new PolicyEnforcedModelGateway(
                new ThreeGateModelGateway(chatRouter, redactor),
                configuration.Policy,
                consent),
            auditSink,
            clock);

        // Embedding endpoint is fully independent: its own tier, address, model and secret.
        var embeddingClient = ModelHttpClientFactory.Create(configuration.Embedding);
        services.AddSingleton(embeddingClient);
        var embeddingBackend = new HttpModelBackend(embeddingClient, new ModelGatewayOptions
        {
            BaseAddress = configuration.Embedding.BaseAddress,
            ChatModel = configuration.Embedding.ChatModel,
            EmbeddingModel = configuration.Embedding.EmbeddingModel,
            ApiKey = configuration.Embedding.ApiKey,
            RequestTimeout = configuration.Embedding.Timeout,
            AllowRemoteEndpoint = true
        });
        services.AddSingleton(embeddingBackend);
        var embeddingEndpointGateway = new EndpointModelGateway(
            embeddingBackend,
            configuration.Embedding,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<EndpointModelGateway>.Instance);
        var embeddingGateway = new AuditedModelGateway(
            new PolicyEnforcedModelGateway(
                new ThreeGateModelGateway(embeddingEndpointGateway, redactor),
                configuration.Policy,
                consent),
            auditSink,
            clock);

        var gateway = new SplitChatEmbeddingGateway(chatGateway, embeddingGateway, configuration.Embedding.Tier);
        services.AddSingleton(gateway);
        services.AddSingleton<IModelGateway>(gateway);
        var standardClient = new GatewayChatClient(gateway, configuration.Policy.DefaultTier);
        services.AddSingleton<IChatClient>(standardClient);
        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(standardClient);

        var capabilityCache = new ModelCapabilityCache(Path.Combine(dataDirectory, "model-capabilities.json"));
        services.AddSingleton(capabilityCache);
        var probeTargets = new List<ModelProbeTarget>();
        if (IsTierAllowed(configuration.Chat.Tier, configuration.Policy))
        {
            probeTargets.Add(new ModelProbeTarget(ModelEndpointRole.Chat, configuration.Chat));
        }

        if (IsTierAllowed(configuration.Embedding.Tier, configuration.Policy))
        {
            probeTargets.Add(new ModelProbeTarget(ModelEndpointRole.Embedding, configuration.Embedding));
        }

        // A real logger, not NullLogger: a capability probe that fails is metadata the diagnostics page
        // renders from the recent log list, and a silent probe left "不可用" without any reason.
        // The outbound guard keeps a public target listed (so the page can explain why) while sending
        // no request until this session's consent is granted.
        services.AddSingleton<IModelCapabilityProber>(provider => new ModelCapabilityProber(
            probeTargets,
            capabilityCache,
            provider.GetRequiredService<ILogger<ModelCapabilityProber>>(),
            clock: clock,
            outboundGuard: tier =>
                tier == ModelEndpointTier.PublicCloud &&
                configuration.Policy.RequirePublicCloudConsent &&
                !consent.IsGranted
                    ? "公网端点需要显式授权：请在「设置 → 模型配置 → 公网模型授权」授予本次运行。"
                    : null));

        services.AddSingleton<IReportRepository, SqliteReportRepository>();
        services.AddSingleton<IWeeklyReportRepository, SqliteWeeklyReportRepository>();
        services.AddSingleton<IRangeReportRepository, SqliteRangeReportRepository>();
        services.AddSingleton<ICalendarRepository, SqliteCalendarRepository>();
        services.AddSingleton<WeeklyReportUseCase>();
        services.AddSingleton(new ReportGenerationOptions { DefaultTier = configuration.Policy.DefaultTier });
        services.AddSingleton<IReportGenerationRunner, ReportGenerationRunner>();
        var documentStyle = EmbeddingProfile.ResolveDocumentStyle(
            configuration.Embedding.EmbeddingModel,
            Environment.GetEnvironmentVariable(EnvironmentNames.EmbeddingDocumentStyle));
        services.AddSingleton(provider => new EventEmbeddingIndexer(
            provider.GetRequiredService<IEventRepository>(),
            provider.GetRequiredService<IVectorIndex>(),
            gateway,
            configuration.Policy.DefaultTier,
            documentStyle,
            provider.GetRequiredService<IRebuildCheckpointStore>()));
        services.AddSingleton<IVectorRebuildProgressSource>(
            provider => provider.GetRequiredService<EventEmbeddingIndexer>());
        // The reconciler is registered only when an embedding model exists; a chat-only setup uses
        // keyword retrieval. A public-cloud endpoint additionally requires runtime consent, checked
        // before each batch, so revoking it stops outbound event text immediately.
        if (configuration.IsConfigured && !string.IsNullOrWhiteSpace(configuration.Embedding.EmbeddingModel))
        {
            services.AddSingleton(new EventIndexOptions { EmbeddingTier = configuration.Embedding.Tier });
            services.AddSingleton<EventIndexWorker>();
        }
        services.AddSingleton(provider => new ModelBenchmarkRunner(
            provider.GetRequiredService<IModelGateway>(),
            configuration.Policy.DefaultTier,
            clock));

        // UI-saved schedule wins; environment variables only seed the first launch.
        var scheduleSettingsStore = new ReportScheduleSettingsStore(dataDirectory);
        services.AddSingleton<IReportScheduleSettingsStore>(scheduleSettingsStore);
        services.AddSingleton(new ReportScheduleSettingsUseCase(scheduleSettingsStore));
        services.AddSingleton(new ReportScheduleOptions { EnableStartupCatchUp = true });
        services.AddSingleton<ReportJobWorker>();
        services.AddSingleton<IReportProgressSource>(provider => provider.GetRequiredService<ReportJobWorker>());
    }

    private static bool IsTierAllowed(ModelEndpointTier tier, ModelPolicy policy) =>
        tier switch
        {
            ModelEndpointTier.LocalOffline => true,
            ModelEndpointTier.CorporateIntranet => policy.AllowIntranet,
            // Consent is checked per probe through the outbound guard, not when the target list is
            // built: granting later in the same session must make probing work without a restart.
            ModelEndpointTier.PublicCloud => policy.AllowPublicCloud,
            _ => false
        };

    internal static float ReadFloatEnvironment(string name, float fallback, float min, float max)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        return float.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? Math.Clamp(value, min, max)
            : fallback;
    }

    internal static int ParseBoundedInt(string? raw, int fallback, int min, int max) =>
        int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? Math.Clamp(value, min, max)
            : fallback;

}
