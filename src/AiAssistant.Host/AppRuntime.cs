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

public sealed class AppRuntime : IAsyncDisposable
{
    /// <summary>
    /// Best-effort model capability probe. Runs off the startup path; failures are logged and the
    /// report pipeline retries on demand, so nothing depends on this completing.
    /// </summary>
    private async Task ProbeModelsAsync(CancellationToken ct)
    {
        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(TimeSpan.FromSeconds(3));
            var model = _services.GetRequiredService<IModelGateway>();
            _ = await model.ProbeAsync(probeCts.Token);
            var prober = _services.GetService<IModelCapabilityProber>();
            if (prober is not null)
            {
                _ = await prober.ProbeAllAsync(forceRefresh: false, probeCts.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _services.GetRequiredService<ILogger<AppRuntime>>().LogInformation(
                "Local model probe timed out; report jobs will retry on demand.");
        }
        catch (Exception ex)
        {
            _services.GetRequiredService<ILogger<AppRuntime>>().LogWarning(
                "Model probe failed with {ExceptionType}.", ex.GetType().Name);
        }
    }

    private readonly ServiceProvider _services;
    private readonly string _dataDirectory;
    private readonly Lazy<RuntimeServices> _runtimeServices;
    private bool _started;

    private AppRuntime(ServiceProvider services, string dataDirectory)
    {
        _services = services;
        _dataDirectory = dataDirectory;
        _runtimeServices = new Lazy<RuntimeServices>(() => new RuntimeServices(
            services.GetRequiredService<IClock>(),
            services.GetRequiredService<ILocalMcpControl>(),
            services.GetRequiredService<IDatabaseMaintenanceService>(),
            services.GetRequiredService<IDataDeletionService>(),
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

    /// <summary>Socket the running GUI listens on so a second launch can show its hidden window.</summary>
    public string InstanceSocketPath => Path.Combine(_dataDirectory, "instance.sock");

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

    /// <summary>
    /// Default data root. macOS uses <c>~/Library/Application Support</c> — the location users, Time
    /// Machine and uninstallers expect — while Windows/Linux keep <c>LocalApplicationData</c> (XDG
    /// <c>~/.local/share</c> on Linux). Earlier builds wrote to <c>~/.local/share</c> on macOS too;
    /// when that directory already holds data and the new one does not, it is kept so an upgrade does
    /// not look like "all my history disappeared".
    /// </summary>
    internal static string ResolveDefaultDataDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!OperatingSystem.IsMacOS())
        {
            return Path.Combine(localAppData, "AiAssistant");
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var preferred = Path.Combine(home, "Library", "Application Support", "AiAssistant");
        var legacy = Path.Combine(localAppData, "AiAssistant");
        return Directory.Exists(legacy) && !Directory.Exists(preferred) ? legacy : preferred;
    }

    public static async Task<AppRuntime> CreateAsync(CancellationToken ct = default)
    {
        var dataDirectory = Environment.GetEnvironmentVariable(EnvironmentNames.DataDirectory);
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            dataDirectory = ResolveDefaultDataDirectory();
        }

        dataDirectory = Path.GetFullPath(dataDirectory);
        Directory.CreateDirectory(dataDirectory);

        var whitelist = (Environment.GetEnvironmentVariable(EnvironmentNames.CaptureDirectories) ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Path.GetFullPath)
            .Distinct(PlatformPaths.Comparer)
            .ToArray();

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
        services.AddSingleton(options);
        services.AddSingleton<IDiagnosticLogReader>(structuredLogProvider);
        services.AddSingleton<IKeyStore>(keyStore);
        var modelSecretAdmin = new ModelSecretAdmin(secretStore);
        services.AddSingleton<IModelSecretAdmin>(modelSecretAdmin);
        services.AddSingleton<IModelConfigurationAdmin>(new ModelConfigurationAdmin(
            Path.GetFullPath(modelsConfigPath),
            modelsConfiguration,
            modelSecretAdmin));
        services.AddSingleton(connectionFactory);
        services.AddSingleton<IMediaStore>(mediaStore);
        services.AddSingleton(mediaStore);
        services.AddSingleton<IRetentionService>(provider => new MediaRetentionService(
            provider.GetRequiredService<IMediaStore>(),
            provider.GetRequiredService<IClock>(),
            provider.GetRequiredService<StorageOptions>(),
            provider.GetRequiredService<ILogger<MediaRetentionService>>()));
        services.AddSingleton<IEventRepository>(eventRepository);
        services.AddSingleton<IDataDeletionService>(new DataDeletionService(connectionFactory, eventRepository));
        services.AddSingleton<IDatabaseMaintenanceService>(maintenance);
        services.AddSingleton<IReportJobQueue>(jobQueue);
        services.AddSingleton<IVectorIndex>(new HybridSqliteVectorIndex(connectionFactory));
        services.AddSingleton(secretStore);
        services.AddSingleton(modelsConfiguration);
        DomainRegistrations.RegisterReports(services, modelsConfiguration, dataDirectory, clock);
        services.AddSingleton(new CapturePipelineOptions { WhitelistedDirectories = whitelist });
        services.AddSingleton<PrivacyBlacklistPolicy>();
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
        DomainRegistrations.RegisterAsrEngine(services, dataDirectory);
        services.AddSingleton<IVadSegmenter, SherpaOnnxVadSegmenter>();
        services.AddSingleton<ISpeakerDiarizationEngine, SherpaOnnxDiarizationEngine>();
        services.AddSingleton<IEventEnrichmentPipeline>(provider => new ProcessingPipeline(
            [
                new RedactionStage(),
                new AudioTranscriptionStage(provider.GetRequiredService<IAsrEngine>()),
                new SpeakerDiarizationStage(provider.GetRequiredService<ISpeakerDiarizationEngine>())
            ],
            provider.GetRequiredService<ILogger<ProcessingPipeline>>()));
        services.AddSingleton<IAudioHub>(provider => new AudioHub(
            provider.GetRequiredService<IAudioCaptureFactory>(),
            provider.GetRequiredService<ILogger<AudioHub>>()));
        var voiceSessionOptions = DomainRegistrations.CreateVoiceSessionOptions();
        DomainRegistrations.RegisterVoice(services, dataDirectory, clock, voiceSessionOptions);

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
        services.AddSingleton<DiagnosticsUseCase>();
        services.AddSingleton<ReportUseCase>();
        RegisterSearchAndLocalApi(services, dataDirectory, keyStore, modelsConfiguration);
        var provider = services.BuildServiceProvider();
        SuppressedExceptionLog.Configure(provider.GetRequiredService<ILoggerFactory>());
        return new AppRuntime(provider, dataDirectory) { LinuxBackendState = linuxBackendState };
    }

    private static void RegisterSearchAndLocalApi(
        IServiceCollection services,
        string dataDirectory,
        IKeyStore keyStore,
        ModelsConfiguration configuration)
    {
        services.AddSingleton<IRangeReportService>(provider => new ActivityRangeReportService(
            provider.GetRequiredService<IEventRepository>(),
            provider.GetRequiredService<IModelGateway>(),
            provider.GetRequiredService<ITextRedactor>(),
            provider.GetRequiredService<ILogger<ActivityRangeReportService>>(),
            provider.GetRequiredService<IClock>(),
            configuration.Policy.DefaultTier,
            provider.GetRequiredService<ReportGenerationOptions>()));
        services.AddSingleton<IReportRasterizer, SkiaReportRasterizer>();
        services.AddSingleton<IReportDocumentRenderer, SkiaReportDocumentRenderer>();
        services.AddSingleton<RangeReportUseCase>();
        var configuredEmbeddingModel = configuration.Embedding.EmbeddingModel;
        var queryPrefix = EmbeddingProfile.ResolveQueryPrefix(
            configuredEmbeddingModel,
            Environment.GetEnvironmentVariable(EnvironmentNames.EmbeddingQueryPrefix));

        services.AddSingleton(new HybridSearchOptions { EmbeddingQueryPrefix = queryPrefix });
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
        services.AddSingleton(CreateMcpOptions(mcpEnabledStore));
        services.AddSingleton(new LocalMcpTokenStore(Path.Combine(dataDirectory, "security"), keyStore));
        services.AddSingleton(provider => new McpToolCatalog(
            provider.GetRequiredService<IEventRepository>(),
            provider.GetRequiredService<IReportRepository>(),
            provider.GetRequiredService<IClock>()));
        services.AddSingleton<LoopbackMcpServer>();
        services.AddSingleton<ILocalMcpControl, LocalMcpControl>();
    }

    private static McpServerOptions CreateMcpOptions(McpEnabledStore store) => new()
    {
        Enabled = ResolveMcpEnabled(store),
        Port = ParseBoundedInt(Environment.GetEnvironmentVariable(EnvironmentNames.McpPort), 47831, 0, 65535),
        MaxRequestsPerMinute = ParseBoundedInt(Environment.GetEnvironmentVariable(EnvironmentNames.McpRpm), 60, 1, 10_000)
    };

    /// <summary>
    /// The explicit environment variable always wins (headless/CLI modes); otherwise the persisted
    /// diagnostics-panel toggle is honoured so the choice survives a restart.
    /// </summary>
    private static bool ResolveMcpEnabled(McpEnabledStore store)
    {
        var envEnabled = Environment.GetEnvironmentVariable(EnvironmentNames.McpEnabled);
        return envEnabled is null
            ? store.Load()
            : string.Equals(envEnabled, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static int ParseBoundedInt(string? raw, int fallback, int min, int max) =>
        int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? Math.Clamp(value, min, max)
            : fallback;

    public async Task StartAsync(CancellationToken ct = default)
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

        // 上一次清理若在"提交行删除"与"擦除文件"之间崩溃，会留下没有任何行引用的 blob。
        // 只在启动时收一遍：此时采集尚未开始，不存在"文件已写、行未提交"的窗口。
        try
        {
            var orphanedBlobs = await _services.GetRequiredService<IMediaStore>().PurgeOrphansAsync(ct);
            if (orphanedBlobs > 0)
            {
                _services.GetRequiredService<ILogger<AppRuntime>>().LogInformation(
                    "Purged {Count} orphaned media blobs left by an interrupted cleanup.",
                    orphanedBlobs);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _services.GetRequiredService<ILogger<AppRuntime>>().LogWarning(
                "Orphan media sweep skipped after {ExceptionType}.", ex.GetType().Name);
        }

        // 老库升级后 FTS 索引是空的：后台补建，不阻塞启动；补建完成前检索自动回退 LIKE。
        if (_services.GetService<IEventRepository>() is ISearchIndexMaintenance searchIndex)
        {
            _ = Task.Run(() => searchIndex.RebuildSearchIndexAsync(ct), CancellationToken.None);
        }

        RecoveredJobCount = await _services.GetRequiredService<IReportJobQueue>().RecoverInterruptedJobsAsync(ct);
        await _services.GetRequiredService<IRetentionService>().StartAsync(ct);

        var macSupervisor = _services.GetService<IMacHelperSupervisor>();
        if (macSupervisor is not null)
        {
            await macSupervisor.StartAsync(ct);
        }

        // 模型探测是网络 IO：模型未启动时必然吃满 3 秒超时，放在主窗口出现之前就是稳定白屏。
        // 改为后台执行，探测结果由能力快照服务持有，界面稍后自然读到。
        _ = Task.Run(() => ProbeModelsAsync(ct), CancellationToken.None);

        await _services.GetRequiredService<ReportJobWorker>().StartAsync(ct);
        await _services.GetRequiredService<LoopbackMcpServer>().StartAsync(ct);
        await _services.GetRequiredService<ICaptureCoordinator>().StartAsync(ct);
        _services.GetRequiredService<ILogger<AppRuntime>>().LogInformation(
            "Runtime initialized cleanly; recoveredJobs={RecoveredJobs}.",
            RecoveredJobCount);
        _started = true;
    }

    /// <summary>Headless MCP-only startup for client conformance checks; never starts capture, reports or the UI.</summary>
    public async Task StartMcpOnlyAsync(CancellationToken ct = default)
    {
        await _services.GetRequiredService<IDatabaseMaintenanceService>().InitializeAsync(ct);
        await _services.GetRequiredService<LoopbackMcpServer>().StartAsync(ct);
    }

    public ShellViewModel CreateShellViewModel() =>
        new(
            new TimelineViewModel(_services.GetRequiredService<TimelineUseCase>()),
            new CaptureControlViewModel(_services.GetRequiredService<CaptureControlUseCase>()),
            new DiagnosticsViewModel(
                _services.GetRequiredService<DiagnosticsUseCase>(),
                Services.Clock,
                _services.GetRequiredService<ILocalMcpControl>(),
                Path.Combine(_dataDirectory, "reports"),
                _services.GetRequiredService<IModelConfigurationAdmin>()),
            new ReportsViewModel(
                _services.GetRequiredService<ReportUseCase>(),
                Path.Combine(_dataDirectory, "reports"),
                Services.Clock,
                _services.GetRequiredService<ReportScheduleSettingsUseCase>(),
                _services.GetRequiredService<RangeReportUseCase>(),
                _services.GetRequiredService<WeeklyReportUseCase>()),
            new VoiceControlViewModel(
                _services.GetRequiredService<IVoiceSession>(),
                _services.GetRequiredService<IVoiceCommandLog>(),
                _services.GetRequiredService<ICommandAudioPlayer>()),
            _services.GetRequiredService<VoiceNavigationHub>(),
            new SearchViewModel(
                _services.GetRequiredService<EvidenceSearchUseCase>(),
                Path.Combine(_dataDirectory, "reports"),
                Services.Clock),
            new DataManagementViewModel(
                _services.GetRequiredService<IDataDeletionService>(),
                Services.Clock,
                _services.GetRequiredService<IDatabaseMaintenanceService>(),
                _services.GetRequiredService<IRetentionService>(),
                _services.GetRequiredService<RetentionSettingsUseCase>()));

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
