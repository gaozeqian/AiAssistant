using AiAssistant.Application.Diagnostics;
using AiAssistant.Application.Policies;
using AiAssistant.Application.Ports;
using AiAssistant.Application.UseCases;
using AiAssistant.Capture;
using AiAssistant.Core.Configuration;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using AiAssistant.Desktop.Services;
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

public sealed class AppRuntime : IAsyncDisposable
{
    private readonly ServiceProvider _services;
    private readonly string _dataDirectory;
    private readonly Lazy<RuntimeServices> _runtimeServices;
    private readonly SemaphoreSlim _captureStartGate = new(1, 1);
    private bool _started;
    private bool _captureStarted;

    private AppRuntime(ServiceProvider services, string dataDirectory)
    {
        _services = services;
        _dataDirectory = dataDirectory;
        _runtimeServices = new Lazy<RuntimeServices>(() => new RuntimeServices(
            services.GetRequiredService<IClock>(),
            services.GetRequiredService<ILocalMcpControl>(),
            services.GetRequiredService<IDatabaseMaintenanceService>(),
            services.GetRequiredService<IDataDeletionService>(),
            services.GetRequiredService<IEventRepository>(),
            services.GetRequiredService<ModelBenchmarkRunner>(),
            services.GetRequiredService<IModelGateway>(),
            services.GetRequiredService<EventEmbeddingIndexer>(),
            services.GetRequiredService<IModelSecretAdmin>(),
            services.GetRequiredService<RangeReportUseCase>(),
            services.GetRequiredService<EvidenceSearchUseCase>(),
            services.GetRequiredService<IAsrEngine>(),
            services.GetRequiredService<IWakeWordDetector>(),
            services.GetRequiredService<IModelCapabilityProber>(),
            services.GetRequiredService<IReportDocumentRenderer>(),
            services.GetService<IMacHelperSupervisor>(),
            services.GetService<ICapabilityProvider>(),
            services.GetService<IImageOcrRecognizer>()));
    }

    /// <summary>Typed service graph resolved once; the only public surface the CLI needs.</summary>
    public RuntimeServices Services => _runtimeServices.Value;

    public int RecoveredJobCount { get; private set; }

    /// <summary>
    /// True when the desktop should withhold capture until the privacy step is accepted/skipped.
    /// Existing installations (or a previously dismissed tray notice) are treated as complete.
    /// </summary>
    public bool IsOnboardingPending { get; private init; }

    /// <summary>
    /// Whether the capture pipeline has actually been started. First-run onboarding defers it, and
    /// the shell must not claim "capturing" before this flips.
    /// </summary>
    public bool IsCaptureStarted => _captureStarted;

    /// <summary>Socket the running GUI listens on so a second launch can show its hidden window.</summary>
    public string InstanceSocketPath => Path.Combine(_dataDirectory, "instance.sock");

    /// <summary>Root for preference/sidecar files that the desktop host owns (e.g. ui-state.json).</summary>
    public string DataDirectory => _dataDirectory;

    public LinuxDisplayBackendState? LinuxBackendState { get; private set; }

    /// <summary>
    /// True only when the platform reports a working system tray. Linux GNOME reports Degraded
    /// (needs StatusNotifierItem/AppIndicator), so there the window close must exit instead of hide.
    /// </summary>
    public bool IsSystemTraySupported => Services.Capabilities?.GetCapabilities()
        .Any(capability => capability.Kind == CapabilityKind.SystemTray &&
                           capability.Status == CapabilityStatus.Supported) == true;

    /// <summary>Starts the macOS Swift helper for commands that need it without starting capture.</summary>
    public async Task StartMacHelperAsync(CancellationToken ct)
    {
        if (Services.MacHelperSupervisor is { } supervisor)
        {
            await supervisor.StartAsync(ct);
        }
    }

    public static async Task<AppRuntime> CreateAsync(CancellationToken ct = default)
    {
        var dataDirectory = Environment.GetEnvironmentVariable(EnvironmentNames.DataDirectory);
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            dataDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AiAssistant");
        }

        dataDirectory = Path.GetFullPath(dataDirectory);
        Directory.CreateDirectory(dataDirectory);

        // UI-saved preferences win over the environment, which only seeds the first launch.
        var preferencesStore = new UserPreferencesStore(dataDirectory);
        var storedPreferences = preferencesStore.Load();
        var environmentWhitelist = ParseCaptureDirectories(
            Environment.GetEnvironmentVariable(EnvironmentNames.CaptureDirectories));
        var whitelist = storedPreferences.CaptureDirectories is { } savedWhitelist
            ? NormalizeCaptureDirectories(savedWhitelist)
            : environmentWhitelist;

        // Environment seeds for the preferences the desktop page can override.
        var environmentIdleSeconds = ParseBoundedInt(
            Environment.GetEnvironmentVariable(EnvironmentNames.CaptureIdleSeconds),
            90,
            UserPreferencesAdmin.MinCadenceSeconds,
            UserPreferencesAdmin.MaxCadenceSeconds);
        var environmentMaxFrameSeconds = ParseBoundedInt(
            Environment.GetEnvironmentVariable(EnvironmentNames.CaptureMaxFrameSeconds),
            90,
            UserPreferencesAdmin.MinCadenceSeconds,
            UserPreferencesAdmin.MaxCadenceSeconds);
        var environmentWakeChime = DomainRegistrations.ResolveWakeChimeFromEnvironment();
        var environmentRecordCommandAudio = string.Equals(
            Environment.GetEnvironmentVariable(EnvironmentNames.VoiceRecordCommandAudio),
            "true",
            StringComparison.OrdinalIgnoreCase);
        var environmentAsrEngine = AsrEngineSelection.Parse(
            Environment.GetEnvironmentVariable(EnvironmentNames.AsrEngine)) == AsrEngineKind.Whisper
            ? "whisper"
            : "sherpa";
        var environmentWhisperModelPath = Environment.GetEnvironmentVariable(EnvironmentNames.WhisperModelPath);
        var environmentMcpPort = ParseBoundedInt(
            Environment.GetEnvironmentVariable(EnvironmentNames.McpPort),
            47831,
            0,
            65535);
        var environmentTheme = Environment.GetEnvironmentVariable(EnvironmentNames.Theme) switch
        {
            "light" => "light",
            "dark" => "dark",
            _ => null
        };

        var options = new StorageOptions { DataDirectory = dataDirectory };
        var clock = new SystemClock();
        var keyStore = new OsProtectedKeyStore(options);
        var connectionFactory = new EncryptedSqliteConnectionFactory(options, keyStore);
        var mediaStore = new AesGcmMediaStore(connectionFactory, keyStore);
        var eventRepository = new SqliteEventRepository(connectionFactory, mediaStore);
        var maintenance = new SqliteDatabaseMaintenanceService(connectionFactory);
        var jobQueue = new SqliteReportJobQueue(connectionFactory, clock);
        var structuredLogProvider = new SanitizedStructuredLoggerProvider(options, clock);
        var linuxBackendState = OperatingSystem.IsLinux() ? new LinuxDisplayBackendState() : null;
        var secretStore = new ProtectedModelSecretStore(Path.Combine(dataDirectory, "secrets"), keyStore);
        var modelsConfigPath = Environment.GetEnvironmentVariable(EnvironmentNames.ModelsConfig);
        if (string.IsNullOrWhiteSpace(modelsConfigPath))
        {
            modelsConfigPath = Path.Combine(dataDirectory, "models.json");
        }

        var modelsConfiguration = await new ModelsConfigurationLoader(
                new ModelSecretResolver(secretStore))
            .LoadAsync(Path.GetFullPath(modelsConfigPath), ct);
        var services = new ServiceCollection();

        services.AddLogging(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Information);
            builder.AddProvider(structuredLogProvider);
        });
        services.AddSingleton<IClock>(clock);
        services.AddSingleton<IRuntimeResourceProbe>(new SystemRuntimeResourceProbe(dataDirectory, clock));
        services.AddSingleton<IDesktopNotificationService, Desktop.DesktopNotificationService>();
        services.AddSingleton(options);
        services.AddSingleton<IDiagnosticLogReader>(structuredLogProvider);
        services.AddSingleton<IKeyStore>(keyStore);
        var modelSecretAdmin = new ModelSecretAdmin(secretStore);
        services.AddSingleton<IModelSecretAdmin>(modelSecretAdmin);
        services.AddSingleton<IModelSecretResolver>(new ModelSecretResolver(secretStore));
        services.AddSingleton<IModelConfigurationAdmin>(provider => new ModelConfigurationAdmin(
            Path.GetFullPath(modelsConfigPath),
            modelsConfiguration,
            modelSecretAdmin,
            provider.GetRequiredService<ILogger<ModelConfigurationAdmin>>()));
        services.AddSingleton<ILocalModelAdvisor>(new LocalModelAdvisor(dataDirectory));
        services.AddSingleton(connectionFactory);
        services.AddSingleton<IMediaStore>(mediaStore);
        services.AddSingleton(mediaStore);
        services.AddSingleton<IRetentionService>(provider => new MediaRetentionService(
            provider.GetRequiredService<IMediaStore>(),
            provider.GetRequiredService<IClock>(),
            provider.GetRequiredService<StorageOptions>(),
            provider.GetRequiredService<ILogger<MediaRetentionService>>()));
        services.AddSingleton<IEventRepository>(eventRepository);
        services.AddSingleton<IEmbeddingBacklog>(eventRepository);
        services.AddSingleton<IDataDeletionService>(provider => new DataDeletionService(
            connectionFactory,
            provider.GetRequiredService<IEventRepository>()));
        services.AddSingleton<IDatabaseMaintenanceService>(maintenance);
        services.AddSingleton<IReportJobQueue>(jobQueue);
        var projectRepository = new SqliteProjectRepository(connectionFactory, clock);
        services.AddSingleton(projectRepository);
        services.AddSingleton<IProjectRepository>(projectRepository);
        services.AddSingleton<IProjectAttributionRepository>(projectRepository);
        services.AddSingleton<ProjectCorrectionUseCase>();
        services.AddSingleton(provider => new ProjectAttributionService(
            provider.GetRequiredService<IProjectRepository>(),
            provider.GetRequiredService<IProjectAttributionRepository>(),
            provider.GetRequiredService<IModelGateway>(),
            provider.GetRequiredService<ILogger<ProjectAttributionService>>(),
            modelsConfiguration.Policy.DefaultTier));
        services.AddSingleton<IVectorIndex>(new HybridSqliteVectorIndex(connectionFactory));
        services.AddSingleton<IRebuildCheckpointStore>(new SqliteRebuildCheckpointStore(connectionFactory));
        services.AddSingleton(secretStore);
        services.AddSingleton(modelsConfiguration);
        DomainRegistrations.RegisterReports(
            services,
            modelsConfiguration,
            dataDirectory,
            clock,
            storedPreferences.PublicCloudConsentHistory);
        services.AddSingleton<IModelConnectionTester>(provider => new ModelConnectionTester(
            provider.GetRequiredService<IModelSecretResolver>(),
            provider.GetService<IPublicCloudConsentAdmin>(),
            logger: provider.GetRequiredService<ILogger<ModelConnectionTester>>()));
        var capturePipelineOptions = new CapturePipelineOptions { WhitelistedDirectories = whitelist };
        services.AddSingleton(capturePipelineOptions);
        var captureCadenceOptions = CreateCaptureCadenceOptions(
            storedPreferences.CaptureIdleSeconds ?? environmentIdleSeconds,
            storedPreferences.CaptureMaxFrameSeconds ?? environmentMaxFrameSeconds);
        services.AddSingleton(captureCadenceOptions);
        var privacyBlacklist = new PrivacyBlacklistPolicy();
        privacyBlacklist.UpdateCustomPatterns(storedPreferences.CaptureBlacklist ?? []);
        services.AddSingleton(privacyBlacklist);
        if (linuxBackendState is not null)
        {
            services.AddSingleton(linuxBackendState);
        }

        if (OperatingSystem.IsWindows())
        {
            PlatformRegistrations.RegisterWindows(services, clock, keyStore, dataDirectory);
        }
        else if (OperatingSystem.IsMacOS())
        {
            PlatformRegistrations.RegisterMacPlatform(services, clock, keyStore);
        }
        else
        {
            PlatformRegistrations.RegisterLinux(services, clock, keyStore, options, linuxBackendState ?? new LinuxDisplayBackendState());
        }

        var sherpaModelDirectory = Environment.GetEnvironmentVariable(EnvironmentNames.SherpaModelDir);
        if (string.IsNullOrWhiteSpace(sherpaModelDirectory))
        {
            sherpaModelDirectory = DomainRegistrations.ResolveModelDirectory(
                dataDirectory,
                "sherpa",
                Path.Combine("kws", "encoder.onnx"),
                "model.int8.onnx",
                Path.Combine("tts", "model.onnx"),
                "silero_vad.onnx");
        }

        services.AddSingleton(new SherpaOnnxOptions { ModelDirectory = Path.GetFullPath(sherpaModelDirectory) });
        DomainRegistrations.RegisterAsrEngine(
            services,
            dataDirectory,
            storedPreferences.AsrEngine,
            storedPreferences.WhisperModelPath);
        services.AddSingleton<IVadSegmenter, SherpaOnnxVadSegmenter>();
        services.AddSingleton<ISpeakerDiarizationEngine, SherpaOnnxDiarizationEngine>();
        services.AddSingleton<IEventEnrichmentPipeline>(provider => new ProcessingPipeline(
            [
                new PerceptualDeduplicationStage(),
                new TextExtractionStage(provider.GetRequiredService<ITextExtractor>()),
                // Must run before redaction: the raw text is what locates sensitive regions.
                new SensitiveMediaStage(
                    provider.GetService<IImageOcrRecognizer>(),
                    preferences: provider.GetService<IUserPreferencesAdmin>()),
                new RedactionStage(),
                new AudioTranscriptionStage(provider.GetRequiredService<IAsrEngine>()),
                new SpeakerDiarizationStage(provider.GetRequiredService<ISpeakerDiarizationEngine>())
            ],
            provider.GetRequiredService<ILogger<ProcessingPipeline>>()));
        services.AddSingleton<IAudioHub>(provider => new AudioHub(
            provider.GetRequiredService<IAudioCaptureFactory>(),
            provider.GetRequiredService<ILogger<AudioHub>>()));

        // The two opt-in evidence channels used to be environment-only. The desktop「隐私与控制」page
        // owns them now: an explicit environment variable pins the channel (headless/enterprise), the
        // persisted switch is honoured otherwise.
        var privacyChannelStore = new PrivacyChannelSettingsStore(dataDirectory);
        services.AddSingleton<IPrivacyChannelSettingsStore>(privacyChannelStore);
        var persistedPrivacyChannels = privacyChannelStore.Load();
        var meetingTranscriptionEnvironment = PrivacyChannelPolicy.ParseMeetingTranscription(
            Environment.GetEnvironmentVariable(EnvironmentNames.MeetingTranscription));
        var browserTabIngestEnvironment = PrivacyChannelPolicy.ParseBrowserTabIngest(
            Environment.GetEnvironmentVariable(EnvironmentNames.BrowserTabIngest));

        // Meeting transcription is opt-in: without the flag the microphone is never opened by this path.
        services.AddSingleton(new MeetingTranscriptionOptions
        {
            Enabled = PrivacyChannelPolicy.Resolve(
                meetingTranscriptionEnvironment,
                persistedPrivacyChannels.MeetingTranscriptionEnabled,
                PrivacyChannelSettings.Default.MeetingTranscriptionEnabled)
        });
        services.AddSingleton<MeetingTranscriptionService>();
        var voiceSessionOptions = DomainRegistrations.CreateVoiceSessionOptions(
            storedPreferences.WakeChimeEnabled,
            storedPreferences.RecordCommandAudio);
        DomainRegistrations.RegisterVoice(services, dataDirectory, clock, voiceSessionOptions);

        services.AddSingleton<IUserPreferencesStore>(preferencesStore);
        services.AddSingleton<IUserPreferencesAdmin>(provider => new UserPreferencesAdmin(
            preferencesStore,
            storedPreferences,
            new UserPreferenceDefaults(
                environmentTheme,
                environmentWhitelist,
                environmentIdleSeconds,
                environmentMaxFrameSeconds,
                environmentWakeChime,
                environmentRecordCommandAudio,
                environmentAsrEngine,
                environmentWhisperModelPath,
                environmentMcpPort),
            voiceSessionOptions,
            captureCadenceOptions,
            provider.GetRequiredService<ILogger<UserPreferencesAdmin>>(),
            clock));

        // Read-only calendar context: occurrences live in the encrypted database, and the CalDAV
        // password lives in its own AES-GCM namespace so model and calendar secrets cannot be
        // decrypted as each other.
        services.AddSingleton(provider => new ProtectedFileSecretStore(
            Path.Combine(dataDirectory, "security", "calendar-secrets.enc"),
            keyName: "calendar-credentials-v1",
            aad: "AiAssistant.Calendar.Credentials.v1",
            keyStore));
        services.AddSingleton<ICalendarCredentialAdmin>(provider => new CalendarCredentialAdmin(
            provider.GetRequiredService<ProtectedFileSecretStore>()));
        services.AddSingleton<IcsFileCalendarSource>(provider => new IcsFileCalendarSource(clock));
        services.AddSingleton<CalDavCalendarSource>(provider => new CalDavCalendarSource(clock));
        services.AddSingleton<ICalendarSyncService>(provider => new CalendarSyncService(
            provider.GetRequiredService<IUserPreferencesAdmin>(),
            provider.GetRequiredService<ICalendarRepository>(),
            provider.GetRequiredService<ICalendarCredentialAdmin>(),
            provider.GetRequiredService<IcsFileCalendarSource>(),
            provider.GetRequiredService<CalDavCalendarSource>(),
            clock,
            provider.GetRequiredService<ILogger<CalendarSyncService>>()));
        services.AddSingleton<ICalendarContextProvider>(provider => new CalendarContextProvider(
            provider.GetRequiredService<ICalendarRepository>(),
            clock,
            provider.GetService<IUserPreferencesAdmin>()));
        services.AddSingleton(provider => new CalendarSyncWorker(
            provider.GetRequiredService<ICalendarSyncService>(),
            provider.GetRequiredService<IUserPreferencesAdmin>(),
            provider.GetRequiredService<ILogger<CalendarSyncWorker>>()));

        // UI-saved retention wins; environment variables only seed the first launch. Applying here
        // happens before capture starts, so the first write already uses the user's policy.
        var retentionSettings = new RetentionSettingsUseCase(
            new RetentionSettingsStore(dataDirectory),
            new RetentionPolicyApplier(options, voiceSessionOptions));
        retentionSettings.ApplyCurrent();
        services.AddSingleton(retentionSettings);

        services.AddSingleton<ICaptureCoordinator>(provider => new BoundedCaptureCoordinator(
            provider.GetServices<ICaptureSource>(),
            provider.GetRequiredService<ITextExtractor>(),
            provider.GetRequiredService<IEventRepository>(),
            provider.GetRequiredService<PrivacyBlacklistPolicy>(),
            provider.GetRequiredService<IClock>(),
            provider.GetRequiredService<CapturePipelineOptions>(),
            provider.GetRequiredService<ILogger<BoundedCaptureCoordinator>>(),
            provider.GetService<IScreenCapture>(),
            provider.GetService<IWindowActivitySource>(),
            provider.GetService<IEventEnrichmentPipeline>()));
        services.AddSingleton<TimelineUseCase>();
        services.AddSingleton<CaptureControlUseCase>();
        services.AddSingleton(provider => new CaptureTransparencyUseCase(
            provider.GetRequiredService<IEventRepository>(),
            provider.GetRequiredService<ICaptureCoordinator>(),
            clock,
            provider.GetService<IUserPreferencesAdmin>()));
        services.AddSingleton<DiagnosticsUseCase>();
        services.AddSingleton<ReportUseCase>();
        // The ingest route only exists while the loopback listener runs, and the listener is off until
        // the user enables local MCP; this flag narrows it further without adding a second listener.
        var browserTabOptions = new BrowserTabIngestOptions
        {
            Enabled = PrivacyChannelPolicy.Resolve(
                browserTabIngestEnvironment,
                persistedPrivacyChannels.BrowserTabIngestEnabled,
                PrivacyChannelSettings.Default.BrowserTabIngestEnabled)
        };
        services.AddSingleton(browserTabOptions);
        services.AddSingleton<IPrivacyChannelControl>(provider => new PrivacyChannelControl(
            provider.GetRequiredService<MeetingTranscriptionOptions>(),
            provider.GetRequiredService<MeetingTranscriptionService>(),
            browserTabOptions,
            provider.GetRequiredService<IPrivacyChannelSettingsStore>(),
            meetingTranscriptionEnvironment,
            browserTabIngestEnvironment,
            provider.GetRequiredService<ILogger<PrivacyChannelControl>>()));
        RegisterSearchAndLocalApi(
            services,
            dataDirectory,
            keyStore,
            modelsConfiguration,
            browserTabOptions,
            storedPreferences.McpPort);
        var provider = services.BuildServiceProvider();
        SuppressedExceptionLog.Configure(provider.GetRequiredService<ILoggerFactory>());
        if (modelsConfiguration.LoadWarning is { } modelWarning)
        {
            provider.GetRequiredService<ILoggerFactory>()
                .CreateLogger("AiAssistant.Models")
                .LogWarning("{ModelConfigurationWarning}", modelWarning);
        }

        WireConsentHistoryPersistence(provider);
        var onboardingState = storedPreferences.OnboardingState
                              ?? (storedPreferences.TrayNoticeSeen == true ? OnboardingState.Done : OnboardingState.NotStarted);
        return new AppRuntime(provider, dataDirectory)
        {
            LinuxBackendState = linuxBackendState,
            IsOnboardingPending = onboardingState.DelaysCapture()
        };
    }

    /// <summary>
    /// Consent changes can come from the settings page or the non-interactive environment grant.
    /// Persisting the metadata trail here keeps both paths on one writer without letting an
    /// already-granted session write secrets or event content into preferences.
    /// </summary>
    private static void WireConsentHistoryPersistence(IServiceProvider provider)
    {
        var consent = provider.GetRequiredService<IPublicCloudConsentAdmin>();
        var preferences = provider.GetRequiredService<IUserPreferencesAdmin>();
        var logger = provider.GetRequiredService<ILogger<AppRuntime>>();
        consent.Changed += (_, _) => _ = PersistConsentHistoryAsync(consent, preferences, logger);
        if (consent.IsGranted)
        {
            // The environment grant happens before the service provider exists; persist that
            // startup event once here so the audit trail covers non-interactive runs too.
            _ = PersistConsentHistoryAsync(consent, preferences, logger);
        }
    }

    private static async Task PersistConsentHistoryAsync(
        IPublicCloudConsentAdmin consent,
        IUserPreferencesAdmin preferences,
        ILogger logger)
    {
        try
        {
            await preferences.SetPublicCloudConsentHistoryAsync(consent.History, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Consent remains effective for this process; the next grant/revoke retries the trail.
            logger.LogWarning(ex, "Failed to persist public-cloud consent history.");
        }
    }

    private static void RegisterSearchAndLocalApi(
        IServiceCollection services,
        string dataDirectory,
        IKeyStore keyStore,
        ModelsConfiguration configuration,
        BrowserTabIngestOptions browserTabOptions,
        int? savedMcpPort)
    {
        services.AddSingleton(provider => new AppCategoryCatalog(
            provider.GetRequiredService<IUserPreferencesAdmin>()));
        services.AddSingleton<IRangeReportService>(provider => new ActivityRangeReportService(
            provider.GetRequiredService<IEventRepository>(),
            provider.GetRequiredService<IModelGateway>(),
            provider.GetRequiredService<ITextRedactor>(),
            provider.GetRequiredService<ILogger<ActivityRangeReportService>>(),
            configuration.Policy.DefaultTier,
            provider.GetRequiredService<ReportGenerationOptions>(),
            provider.GetRequiredService<AppCategoryCatalog>(),
            provider.GetService<IProjectRepository>(),
            provider.GetService<ProjectAttributionService>(),
            provider.GetService<ICalendarContextProvider>()));
        services.AddSingleton<IMeetingReviewService>(provider => new MeetingReviewService(
            provider.GetRequiredService<IEventRepository>(),
            provider.GetRequiredService<IModelGateway>(),
            provider.GetRequiredService<ITextRedactor>(),
            provider.GetRequiredService<ILogger<MeetingReviewService>>(),
            configuration.Policy.DefaultTier));
        services.AddSingleton<IReportRasterizer, SkiaReportRasterizer>();
        services.AddSingleton<IReportDocumentRenderer, SkiaReportDocumentRenderer>();
        services.AddSingleton<RangeReportUseCase>();
        var configuredEmbeddingModel = configuration.Embedding.EmbeddingModel;
        var queryPrefix = EmbeddingProfile.ResolveQueryPrefix(
            configuredEmbeddingModel,
            Environment.GetEnvironmentVariable(EnvironmentNames.EmbeddingQueryPrefix));

        var searchTopK = ParseBoundedInt(
            Environment.GetEnvironmentVariable(EnvironmentNames.SearchTopK),
            12,
            1,
            50);
        services.AddSingleton(new HybridSearchOptions
        {
            EmbeddingQueryPrefix = queryPrefix,
            TopK = searchTopK
        });
        services.AddSingleton<IEvidenceSearch>(provider => new HybridSearchService(
            provider.GetRequiredService<IEventRepository>(),
            provider.GetRequiredService<IVectorIndex>(),
            provider.GetRequiredService<IModelGateway>(),
            provider.GetRequiredService<HybridSearchOptions>(),
            provider.GetRequiredService<ILogger<HybridSearchService>>(),
            ensureIndexed: async ct =>
            {
                var vectors = provider.GetRequiredService<IVectorIndex>();
                var metadata = await vectors.GetMetadataAsync(ct);
                if (metadata.IndexedCount > 0)
                {
                    return;
                }

                bool hasEvents = false;
                await foreach (var _ in provider.GetRequiredService<IEventRepository>()
                                   .QueryAsync(new EventQuery(Limit: 1), ct))
                {
                    hasEvents = true;
                    break;
                }

                if (hasEvents)
                {
                    await provider.GetRequiredService<EventEmbeddingIndexer>().RebuildAllAsync(ct);
                }
            },
            tier: configuration.Policy.DefaultTier));
        services.AddSingleton<IEvidenceQuestionAnswerer>(provider => new EvidenceQuestionAnswerUseCase(
            provider.GetRequiredService<IEvidenceSearch>(),
            provider.GetRequiredService<IModelGateway>(),
            provider.GetRequiredService<ILogger<EvidenceQuestionAnswerUseCase>>(),
            configuration.Policy.DefaultTier));
        services.AddSingleton<EvidenceSearchUseCase>();

        var mcpEnabledStore = new McpEnabledStore(dataDirectory);
        services.AddSingleton(mcpEnabledStore);
        services.AddSingleton(CreateMcpOptions(mcpEnabledStore, savedMcpPort));
        services.AddSingleton(new LocalMcpTokenStore(Path.Combine(dataDirectory, "security"), keyStore));
        services.AddSingleton(provider => new ProjectSummaryService(
            provider.GetRequiredService<IEventRepository>(),
            provider.GetRequiredService<IProjectRepository>(),
            provider.GetRequiredService<IProjectAttributionRepository>()));
        services.AddSingleton(provider => new ReportEvidenceReader(
            provider.GetRequiredService<IReportRepository>()));
        services.AddSingleton(provider => new McpToolCatalog(
            provider.GetRequiredService<IEventRepository>(),
            provider.GetRequiredService<IReportRepository>(),
            provider.GetRequiredService<IClock>(),
            provider.GetRequiredService<ProjectSummaryService>(),
            provider.GetRequiredService<ReportEvidenceReader>()));
        services.AddSingleton(provider => new BrowserTabIngestHandler(
            provider.GetRequiredService<IEventRepository>(),
            provider.GetRequiredService<IClock>(),
            provider.GetRequiredService<PrivacyBlacklistPolicy>(),
            provider.GetRequiredService<ITextRedactor>(),
            browserTabOptions,
            provider.GetRequiredService<ILogger<BrowserTabIngestHandler>>(),
            provider.GetService<ICaptureCoordinator>()));
        services.AddSingleton<LoopbackMcpServer>();
        services.AddSingleton<ILocalMcpControl, LocalMcpControl>();
    }

    private static McpServerOptions CreateMcpOptions(McpEnabledStore store, int? savedPort)
    {
        var environmentEnabled = Environment.GetEnvironmentVariable(EnvironmentNames.McpEnabled);
        var environmentPort = Environment.GetEnvironmentVariable(EnvironmentNames.McpPort);

        return new McpServerOptions
        {
            Enabled = environmentEnabled is null
                ? store.Load()
                : string.Equals(environmentEnabled, "true", StringComparison.OrdinalIgnoreCase),
            EnabledByEnvironment = environmentEnabled is not null,
            Port = savedPort ?? ParseBoundedInt(environmentPort, 47831, 0, 65535),
            PortFromUi = savedPort is not null,
            PortFromEnvironment = !string.IsNullOrWhiteSpace(environmentPort),
            MaxRequestsPerMinute = ParseBoundedInt(
                Environment.GetEnvironmentVariable(EnvironmentNames.McpRpm),
                60,
                1,
                10_000)
        };
    }

    /// <summary>
    /// Capture cadence. Accessibility-first is on by default because it strictly reduces screenshots
    /// for applications whose text is readable; the two numeric knobs only bound how long a stable
    /// window can go without a frame and when idleness stops frames.
    /// </summary>
    private static ScreenCaptureCadenceOptions CreateCaptureCadenceOptions(
        int idleSeconds,
        int maxFrameSeconds)
    {
        var accessibilityFirst = !string.Equals(
            Environment.GetEnvironmentVariable(EnvironmentNames.CaptureAccessibilityFirst),
            "false",
            StringComparison.OrdinalIgnoreCase);

        return new ScreenCaptureCadenceOptions
        {
            Enabled = accessibilityFirst,
            MaxCaptureInterval = TimeSpan.FromSeconds(Math.Clamp(
                maxFrameSeconds,
                UserPreferencesAdmin.MinCadenceSeconds,
                UserPreferencesAdmin.MaxCadenceSeconds)),
            IdleSuppressionThreshold = TimeSpan.FromSeconds(Math.Clamp(
                idleSeconds,
                UserPreferencesAdmin.MinCadenceSeconds,
                UserPreferencesAdmin.MaxCadenceSeconds))
        };
    }

    private static string[] ParseCaptureDirectories(string? raw) =>
        NormalizeCaptureDirectories((raw ?? string.Empty).Split(
            Path.PathSeparator,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private static string[] NormalizeCaptureDirectories(IEnumerable<string> directories)
    {
        var normalized = new List<string>();
        foreach (var directory in directories)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                continue;
            }

            try
            {
                normalized.Add(Path.GetFullPath(directory.Trim()));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                SuppressedExceptionLog.Trace("Host.AppRuntime.NormalizeCaptureDirectories", ex);
            }
        }

        return normalized.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static int ParseBoundedInt(string? raw, int fallback, int min, int max) =>
        int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? Math.Clamp(value, min, max)
            : fallback;

    public async Task StartAsync(bool startCapture = true, CancellationToken ct = default)
    {
        if (_started)
        {
            return;
        }

        var maintenance = _services.GetRequiredService<IDatabaseMaintenanceService>();
        // A restore staged from the UI replaces the database, key envelope and media, so it runs
        // before anything opens the database or starts writing.
        if (await maintenance.ApplyStagedRestoreAsync(ct))
        {
            _services.GetRequiredService<ILogger<AppRuntime>>().LogInformation(
                "Staged encrypted backup restored before runtime initialization.");
        }

        await maintenance.InitializeAsync(ct);
        RecoveredJobCount = await _services.GetRequiredService<IReportJobQueue>().RecoverInterruptedJobsAsync(ct);
        await _services.GetRequiredService<IRetentionService>().StartAsync(ct);

        var macSupervisor = _services.GetService<IMacHelperSupervisor>();
        if (macSupervisor is not null)
        {
            await macSupervisor.StartAsync(ct);
        }

        using (var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            probeCts.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                var model = _services.GetRequiredService<IModelGateway>();
                _ = await model.ProbeAsync(probeCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                _services.GetRequiredService<ILogger<AppRuntime>>().LogInformation(
                    "Local model probe timed out; report jobs will retry on demand.");
            }
        }

        // Capability probing costs a generation per request (a cold local model answers in ~10s), so
        // it runs in the background and the diagnostics page reads the cache instead.
        _services.GetService<IModelCapabilityProber>()?.RequestProbe();

        // Read-only calendar refresh runs in the background; a disabled source makes no request.
        _services.GetService<CalendarSyncWorker>()?.Start();
        await _services.GetRequiredService<ReportJobWorker>().StartAsync(ct);
        if (_services.GetService<EventIndexWorker>() is { } indexWorker)
        {
            await indexWorker.StartAsync(ct);
        }

        await _services.GetRequiredService<LoopbackMcpServer>().StartAsync(ct);
        if (startCapture)
        {
            await StartCaptureAsync(ct);
        }

        _services.GetRequiredService<ILogger<AppRuntime>>().LogInformation(
            "Runtime initialized cleanly; recoveredJobs={RecoveredJobs}, captureStarted={CaptureStarted}.",
            RecoveredJobCount,
            _captureStarted);
        _started = true;
    }

    /// <summary>
    /// Starts capture and the opt-in meeting channel. Idempotent: the first-run wizard calls it
    /// after privacy acceptance, while normal startups call it from <see cref="StartAsync"/>.
    /// </summary>
    public async Task StartCaptureAsync(CancellationToken ct = default)
    {
        await _captureStartGate.WaitAsync(ct);
        try
        {
            if (_captureStarted)
            {
                return;
            }

            await _services.GetRequiredService<ICaptureCoordinator>().StartAsync(ct);
            await _services.GetRequiredService<MeetingTranscriptionService>().StartAsync(ct);
            _captureStarted = true;
        }
        finally
        {
            _captureStartGate.Release();
        }
    }

    /// <summary>Headless MCP-only startup for client conformance checks; never starts capture, reports or the UI.</summary>
    public async Task StartMcpOnlyAsync(CancellationToken ct = default)
    {
        await _services.GetRequiredService<IDatabaseMaintenanceService>().InitializeAsync(ct);
        await _services.GetRequiredService<LoopbackMcpServer>().StartAsync(ct);
    }

    /// <summary>
    /// Read-only startup facts for the diagnostics page. These knobs only exist as environment
    /// variables; showing the effective state keeps support from asking users to inspect a shell.
    /// Paths are reduced to their source to preserve the "no full paths in diagnostics" promise.
    /// </summary>
    private RuntimeDiagnosticsSummary CreateRuntimeDiagnosticsSummary()
    {
        var cadence = _services.GetRequiredService<ScreenCaptureCadenceOptions>();
        var voice = _services.GetService<SherpaVoiceOptions>();

        return new RuntimeDiagnosticsSummary(
            CaptureCadenceText: cadence.Enabled
                ? "事件驱动（无障碍文本优先，键鼠空闲后抑制截屏）"
                : "每次心跳都截屏（无障碍优先已关闭）",
            DisplayBackendText: DescribeDisplayBackend(),
            AsrTuningText: voice is null
                ? "语音未接入"
                : $"唤醒得分 {voice.KeywordsScore:0.###} · 判定阈值 {voice.KeywordsThreshold:0.###}",
            AsrModelSourceText: string.IsNullOrWhiteSpace(
                Environment.GetEnvironmentVariable(EnvironmentNames.SherpaModelDir))
                ? "自动解析：数据目录优先，其次随包目录"
                : "由部署配置指定");
    }

    private string? DescribeDisplayBackend()
    {
        var backend = _services.GetService<LinuxDisplayBackendState>();
        if (backend is null)
        {
            return null;
        }

        var name = backend.Decision.Backend switch
        {
            LinuxDisplayBackendKind.Wayland => "Wayland",
            LinuxDisplayBackendKind.X11 => "X11",
            _ => "不可用"
        };
        var pipeWireText = _services.GetService<WaylandPipeWireOptions>() switch
        {
            null => "未接入",
            { EnablePipeWire: true } => "可用",
            _ => "已禁用"
        };

        return $"{name} · PipeWire {pipeWireText} · {backend.Decision.Summary}";
    }

    public ShellViewModel CreateShellViewModel()
    {
        var preferences = _services.GetRequiredService<IUserPreferencesAdmin>();
        var navigation = new ShellNavigationHub();
        var captureControl = _services.GetRequiredService<CaptureControlUseCase>();
        var capture = new CaptureControlViewModel(
            captureControl,
            _services.GetRequiredService<IPrivacyChannelControl>(),
            preferences,
            _services.GetRequiredService<CaptureTransparencyUseCase>());
        var settings = new SettingsViewModel(
            _services.GetRequiredService<ILocalMcpControl>(),
            _services.GetRequiredService<IModelConfigurationAdmin>(),
            preferences,
            _services.GetRequiredService<IPublicCloudConsentAdmin>(),
            _services.GetRequiredService<IModelConnectionTester>(),
            _services.GetService<IVectorRebuildProgressSource>(),
            _services.GetService<ILocalModelAdvisor>(),
            _services.GetService<IProjectRepository>(),
            _services.GetService<ICalendarSyncService>(),
            _services.GetService<ICalendarCredentialAdmin>());
        var diagnostics = new DiagnosticsViewModel(
            _services.GetRequiredService<DiagnosticsUseCase>(),
            Path.Combine(_dataDirectory, "reports"),
            Services.Clock,
            CreateRuntimeDiagnosticsSummary(),
            _services.GetService<IRuntimeResourceProbe>(),
            navigation);
        var onboarding = new OnboardingViewModel(
            preferences,
            _services.GetService<ICapabilityProvider>(),
            capture,
            settings.ModelConfig,
            StartCaptureAsync,
            _services.GetService<ILocalModelAdvisor>());
        var voice = new VoiceControlViewModel(
            _services.GetRequiredService<IVoiceSession>(),
            _services.GetRequiredService<IVoiceCommandLog>(),
            _services.GetRequiredService<ICommandAudioPlayer>(),
            preferences,
            Services.Clock);
        var data = new DataManagementViewModel(
            _services.GetRequiredService<IDataDeletionService>(),
            Services.Clock,
            _services.GetRequiredService<IDatabaseMaintenanceService>(),
            _services.GetRequiredService<IRetentionService>(),
            _services.GetRequiredService<RetentionSettingsUseCase>());
        var meetings = new MeetingsViewModel(
            _services.GetRequiredService<IMeetingReviewService>(),
            Services.Clock,
            navigation);
        return new ShellViewModel(
            new TimelineViewModel(
                _services.GetRequiredService<TimelineUseCase>(),
                preferences,
                captureControl,
                _services.GetRequiredService<ProjectCorrectionUseCase>(),
                navigation),
            capture,
            diagnostics,
            new ReportsViewModel(
                _services.GetRequiredService<ReportUseCase>(),
                Path.Combine(_dataDirectory, "reports"),
                Services.Clock,
                _services.GetRequiredService<ReportScheduleSettingsUseCase>(),
                _services.GetRequiredService<RangeReportUseCase>(),
                _services.GetRequiredService<WeeklyReportUseCase>(),
                _services.GetRequiredService<IReportProgressSource>(),
                _services.GetRequiredService<IDesktopNotificationService>(),
                preferences,
                navigation),
            voice,
            _services.GetRequiredService<VoiceNavigationHub>(),
            new SearchViewModel(
                _services.GetRequiredService<EvidenceSearchUseCase>(),
                Path.Combine(_dataDirectory, "reports"),
                Services.Clock),
            data,
            preferences,
            onboarding,
            meetings,
            settings,
            navigation,
            dataDirectory: _dataDirectory,
            isCaptureStarted: () => IsCaptureStarted);
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
    }

    /// <summary>
    /// Resolves an optional model folder: the user data directory wins when it already contains
    /// model assets (so users can override a bundled model), otherwise the folder shipped next to
    /// the executable by the installer is used. Callers handle explicit environment overrides first.
    /// </summary>
}
