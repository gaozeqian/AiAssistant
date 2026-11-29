using System.Threading.Channels;
using AiAssistant.Application.Policies;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using Microsoft.Extensions.Logging;

namespace AiAssistant.Capture;

public sealed class CapturePipelineOptions
{
    public static TimeSpan MaximumShutdownDrainTimeout { get; } = TimeSpan.FromSeconds(30);
    public int BoundedQueueCapacity { get; init; } = 64;

    /// <summary>
    /// 待处理媒体的字节预算。条数上限无法反映真实内存：4K 截图 PNG 每帧可达数 MB，
    /// 64 条在 4K 下就是数百 MB，远超常驻内存目标。超过预算时拒绝入队并记 Overload 缺口。
    /// </summary>
    public long MaxPendingMediaBytes { get; init; } = 64L * 1024 * 1024;
    public IReadOnlyList<string> WhitelistedDirectories { get; init; } = [];
    public TimeSpan PeriodicFallbackInterval { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan DuplicateCoalesceWindow { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 单帧文本提取上限。本机实测 RapidOCR 1080p 文本页热态约 3.5 秒、冷启约 9.3 秒；
    /// 2 秒会让热态文本页必然超时，等于 OCR 兜底永远拿不到正文。冷启那一帧仍会超时，
    /// 之后复用已加载的会话即可落在 4 秒内。
    /// </summary>
    public TimeSpan TextExtractionTimeout { get; init; } = TimeSpan.FromSeconds(4);

    /// <summary>
    /// 多显示器共用一轮文字提取预算，预算用尽后仍保留已采样的截图。必须小于
    /// <see cref="PeriodicFallbackInterval"/>，否则一轮提取会跨过下一个采集周期、队列开始积压。
    /// </summary>
    public TimeSpan CaptureRoundTextBudget { get; init; } = TimeSpan.FromSeconds(8);
    public TimeSpan ShutdownDrainTimeout { get; init; } = MaximumShutdownDrainTimeout;
}

public sealed class BoundedCaptureCoordinator : ICaptureCoordinator
{
    private sealed record ControlCommand(
        string? Action, OccurredTimestamp? Timestamp, IReadOnlyList<string>? Patterns, TaskCompletionSource Ack);

    private sealed record QueuedSample(CapturedSample Sample, CancellationToken Period);
    private sealed class PendingSample(OccurredTimestamp timestamp, CancellationToken period, CancellationToken caller)
    {
        public OccurredTimestamp Timestamp { get; } = timestamp;
        public CancellationToken Period { get; } = period;
        public CancellationToken Caller { get; } = caller;
    }

    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(2);

    /// <summary>能力不可用或源意外结束时，重试的间隔上限。</summary>
    private static readonly TimeSpan CapabilityRecheckInterval = TimeSpan.FromSeconds(30);

    public static TimeSpan MaximumShutdownDuration { get; } =
        CapturePipelineOptions.MaximumShutdownDrainTimeout + CleanupTimeout * 2;
    private readonly IReadOnlyList<ICaptureSource> _sources;
    private readonly IScreenCapture? _screenCapture;
    private readonly IWindowActivitySource? _windowActivitySource;
    private readonly PrivacyBlacklistPolicy _blacklistPolicy;
    private readonly IClock _clock;
    private readonly CapturePipelineOptions _options;
    private readonly ILogger<BoundedCaptureCoordinator> _logger;
    private readonly CaptureSampleProcessor _sampleProcessor;
    private readonly CaptureControlAuditWriter _controlAudit;
    private readonly int _capacity;
    private readonly long _maxPendingMediaBytes;
    private readonly TimeSpan _drainTimeout;

    private readonly Lock _sync = new();
    private readonly Queue<ControlCommand> _controls = new();
    private readonly Channel<QueuedSample> _dataChannel;
    private readonly Channel<byte> _work = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropWrite
    });
    private readonly HashSet<PendingSample> _pending = [];
    private readonly CancellationTokenSource _sourceCts = new();
    private readonly CancellationTokenSource _consumerCts = new();
    private readonly CancellationTokenSource _diagnosticCts = new();
    private readonly List<Task> _sourceTasks = [];
    private Task? _consumerTask;
    private Task? _diagnosticTask;
    private Task? _disposeTask;
    private CancellationTokenSource _capturePeriod = new();
    private TaskCompletionSource? _resumeSignal;
    private DateTimeOffset _resumeCutoffUtc = DateTimeOffset.MinValue;
    private volatile bool _isPaused;
    private bool _stopping;
    private bool _abandonDrain;
    private bool _manualCaptureInProgress;
    private QueuedSample? _inFlight;
    private ControlCommand? _controlInFlight;

    private long _queuedMediaBytes;
    private long _persistedEvents;
    private long _coalescedDuplicateFrames;
    private long _droppedByBlacklist;
    private long _droppedByPauseTransition;
    private long _controlCommandsProcessed;

    public BoundedCaptureCoordinator(
        IEnumerable<ICaptureSource> sources,
        ITextExtractor textExtractor,
        IEventRepository eventRepository,
        PrivacyBlacklistPolicy blacklistPolicy,
        IClock clock,
        CapturePipelineOptions options,
        ILogger<BoundedCaptureCoordinator> logger,
        IScreenCapture? screenCapture = null,
        IWindowActivitySource? windowActivitySource = null,
        IEventEnrichmentPipeline? enrichmentPipeline = null)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(textExtractor);
        ArgumentNullException.ThrowIfNull(eventRepository);
        ArgumentNullException.ThrowIfNull(blacklistPolicy);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _sources = sources.ToArray();
        _blacklistPolicy = blacklistPolicy;
        _clock = clock;
        _options = options;
        _logger = logger;
        _screenCapture = screenCapture;
        _windowActivitySource = windowActivitySource;
        _capacity = Math.Max(1, options.BoundedQueueCapacity);
        _maxPendingMediaBytes = Math.Max(0L, options.MaxPendingMediaBytes);
        _drainTimeout = TimeSpan.FromTicks(Math.Clamp(
            options.ShutdownDrainTimeout.Ticks, 0, CapturePipelineOptions.MaximumShutdownDrainTimeout.Ticks));
        _controlAudit = new CaptureControlAuditWriter(eventRepository, clock, logger);
        _sampleProcessor = new CaptureSampleProcessor(
            textExtractor, eventRepository, blacklistPolicy, options, logger, enrichmentPipeline,
            timestamp => _controlAudit.RecordGap(CaptureGapMetadata.TextExtractionFailure, timestamp));

        _dataChannel = Channel.CreateBounded<QueuedSample>(new BoundedChannelOptions(_capacity)
        {
            FullMode = BoundedChannelFullMode.Wait
        });
    }

    public bool IsPaused => _isPaused;

    public IReadOnlyList<string> BlacklistedPatterns => _blacklistPolicy.GetEffectivePatterns();

    public event EventHandler<CapturePipelineMetrics>? MetricsUpdated;

    public CapturePipelineMetrics GetMetricsSnapshot() => new(
        _isPaused,
        _dataChannel.Reader.Count,
        Interlocked.Read(ref _persistedEvents),
        Interlocked.Read(ref _coalescedDuplicateFrames),
        Interlocked.Read(ref _droppedByBlacklist),
        _controlAudit.GapCount(CaptureGapMetadata.Overload),
        Interlocked.Read(ref _controlCommandsProcessed),
        _controlAudit.GapCount(CaptureGapMetadata.PersistenceFailure),
        _controlAudit.GapCount(CaptureGapMetadata.Shutdown),
        _controlAudit.GapCount(CaptureGapMetadata.SourceFailure),
        _controlAudit.GapCount(CaptureGapMetadata.TextExtractionFailure),
        _controlAudit.GapCount(CaptureGapMetadata.ShutdownUnconfirmed),
        Interlocked.Read(ref _droppedByPauseTransition));

    public Task StartAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            if (_consumerTask is not null)
            {
                return Task.CompletedTask;
            }

            _consumerTask = Task.Run(() => RunConsumerLoopAsync(_consumerCts.Token), CancellationToken.None);
            _diagnosticTask = Task.Run(() => _controlAudit.RunGapWriterAsync(_diagnosticCts.Token), CancellationToken.None);
            var context = new CaptureContext(_options.WhitelistedDirectories, _options.PeriodicFallbackInterval);
            foreach (var source in _sources)
            {
                _sourceTasks.Add(Task.Run(() => PumpSourceAsync(source, context, _sourceCts.Token), CancellationToken.None));
            }
        }

        return Task.CompletedTask;
    }

    public Task PauseAsync(string reason, CancellationToken ct) => ChangePauseAsync(paused: true, ct);

    public Task ResumeAsync(CancellationToken ct) => ChangePauseAsync(paused: false, ct);

    private Task ChangePauseAsync(bool paused, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Task ack;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            if (_isPaused == paused)
            {
                return Task.CompletedTask;
            }

            var timestamp = _clock.Now();
            _isPaused = paused;
            if (paused)
            {
                _resumeSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Interlocked.Add(ref _droppedByPauseTransition, _pending.Count(item =>
                    !item.Period.IsCancellationRequested && !item.Caller.IsCancellationRequested));
                _pending.Clear();
                CancelCapturePeriod();
            }
            else
            {
                _resumeCutoffUtc = timestamp.OccurredAtUtc;
                _capturePeriod = new CancellationTokenSource();
                _resumeSignal!.TrySetResult();
                _resumeSignal = null;
            }

            ack = EnqueueControl(paused ? "CapturePaused" : "CaptureResumed", timestamp, null);
        }

        NotifyMetrics();
        return ack.WaitAsync(ct);
    }

    public Task SetBlacklistedPatternsAsync(IReadOnlyList<string> patterns, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(patterns);
        ct.ThrowIfCancellationRequested();
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            return EnqueueControl(null, null, patterns).WaitAsync(ct);
        }
    }

    private Task EnqueueControl(string? action, OccurredTimestamp? timestamp, IReadOnlyList<string>? patterns)
    {
        var ack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _controls.Enqueue(new ControlCommand(action, timestamp, patterns, ack));
        _work.Writer.TryWrite(0);
        return ack.Task;
    }

    public Task SubmitSampleAsync(CapturedSample sample, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sample);
        ct.ThrowIfCancellationRequested();
        CancellationToken period;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            if (_isPaused)
            {
                return Task.CompletedTask;
            }

            period = _capturePeriod.Token;
        }

        return SubmitSampleAsync(sample, period, ct);
    }

    private async Task SubmitSampleAsync(CapturedSample sample, CancellationToken period, CancellationToken ct)
    {
        PendingSample? pending = null;
        CancellationTokenSource? waitCts = null;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                lock (_sync)
                {
                    if (period.IsCancellationRequested || _isPaused || sample.Timestamp.OccurredAtUtc < _resumeCutoffUtc)
                    {
                        return;
                    }

                    if (_blacklistPolicy.IsExcluded(sample.AppName, sample.WindowTitle))
                    {
                        Interlocked.Increment(ref _droppedByBlacklist);
                        break;
                    }

                    if (_stopping)
                    {
                        _controlAudit.RecordGap(CaptureGapMetadata.Shutdown, sample.Timestamp);
                        break;
                    }

                    var sampleBytes = sample.RawMediaBytes?.Length ?? 0;
                    if (sampleBytes > 0 && _maxPendingMediaBytes > 0 &&
                        Interlocked.Read(ref _queuedMediaBytes) + sampleBytes > _maxPendingMediaBytes)
                    {
                        _controlAudit.RecordGap(CaptureGapMetadata.Overload, sample.Timestamp);
                        break;
                    }

                    if (_dataChannel.Writer.TryWrite(new QueuedSample(sample, period)))
                    {
                        if (sampleBytes > 0)
                        {
                            Interlocked.Add(ref _queuedMediaBytes, sampleBytes);
                        }

                        if (pending is not null)
                        {
                            _pending.Remove(pending);
                        }

                        _work.Writer.TryWrite(0);
                        break;
                    }

                    if (pending is null)
                    {
                        // 等待者也占用内存：只允许有限数量的等待写入，超出时不驱逐已接受样本。
                        if (_pending.Count >= _capacity)
                        {
                            _controlAudit.RecordGap(CaptureGapMetadata.Overload, sample.Timestamp);
                            break;
                        }

                        pending = new PendingSample(sample.Timestamp, period, ct);
                        _pending.Add(pending);
                        waitCts = CancellationTokenSource.CreateLinkedTokenSource(period, ct);
                    }
                }

                if (!await _dataChannel.Writer.WaitToWriteAsync(waitCts!.Token))
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (period.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // 暂停和退出都撤销尚未入队的写入，不能跨采集轮次提交。
        }
        finally
        {
            if (pending is not null)
            {
                lock (_sync)
                {
                    _pending.Remove(pending);
                }
            }

            waitCts?.Dispose();
        }

        NotifyMetrics();
    }

    public async Task CaptureImmediateSnapshotAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        CancellationToken period;
        lock (_sync)
        {
            if (_stopping || _isPaused || _manualCaptureInProgress)
            {
                return;
            }

            _manualCaptureInProgress = true;
            period = _capturePeriod.Token;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, period);
        try
        {
            await CaptureSnapshotAsync(period, linked.Token);
        }
        catch (OperationCanceledException) when (period.IsCancellationRequested && !ct.IsCancellationRequested)
        {
        }
        finally
        {
            lock (_sync)
            {
                _manualCaptureInProgress = false;
            }
        }
    }

    private async Task CaptureSnapshotAsync(CancellationToken period, CancellationToken ct)
    {
        CapturedSample? sample = null;
        IReadOnlyList<ScreenCaptureFrame>? frames = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (_windowActivitySource is not null && _windowActivitySource.Capability.IsOperational)
            {
                sample = await _windowActivitySource.GetCurrentForegroundAsync(ct);
            }

            ct.ThrowIfCancellationRequested();
            sample ??= new CapturedSample(_clock.Now(), SourceKind.ScreenFrame, "Desktop", "Manual Snapshot");
            if (_screenCapture is not null && _screenCapture.Capability.IsOperational)
            {
                frames = await _screenCapture.CaptureDisplaysAsync(new ScreenCaptureTarget(sample.NativeWindowHandle), ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            RecordSourceFailure(SourceKind.ScreenFrame, ex);
            throw new InvalidOperationException("无法完成手动快照。");
        }

        if (frames is not { Count: > 0 })
        {
            await SubmitSampleAsync(sample, period, ct);
            return;
        }

        var roundId = Guid.NewGuid().ToString("N");
        foreach (var frame in frames)
        {
            ct.ThrowIfCancellationRequested();
            var metadata = ScreenCaptureMetadata.FromDisplay(frame);
            var item = frame.IsForegroundDisplay
                ? sample with
                {
                    Timestamp = frame.Timestamp,
                    Source = SourceKind.ScreenFrame,
                    RawMediaBytes = frame.EncodedPngBytes,
                    MediaKind = ContentKind.ScreenshotPng,
                    PerceptualHash = frame.PerceptualHash,
                    Metadata = metadata,
                    CaptureRoundId = roundId
                }
                : new CapturedSample(
                    frame.Timestamp,
                    SourceKind.ScreenFrame,
                    "Desktop",
                    frame.Display is null ? "显示器" : $"显示器 {frame.Display.Name}",
                    RawMediaBytes: frame.EncodedPngBytes,
                    MediaKind: ContentKind.ScreenshotPng,
                    PerceptualHash: frame.PerceptualHash,
                    Metadata: metadata,
                    CaptureRoundId: roundId);
            await SubmitSampleAsync(item, period, ct);
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            if (_disposeTask is not null)
            {
                return new ValueTask(_disposeTask);
            }

            _stopping = true;
            foreach (var pending in _pending)
            {
                if (!pending.Period.IsCancellationRequested && !pending.Caller.IsCancellationRequested)
                {
                    _controlAudit.RecordGap(CaptureGapMetadata.Shutdown, pending.Timestamp);
                }
            }

            if (!_isPaused)
            {
                CancelCapturePeriod();
            }

            var stopSources = _sourceCts.CancelAsync();
            _dataChannel.Writer.TryComplete();
            _work.Writer.TryWrite(0);
            _disposeTask = Task.Run(() => DisposeCoreAsync(stopSources));
            return new ValueTask(_disposeTask);
        }
    }

    private void CancelCapturePeriod()
    {
        var period = _capturePeriod;
        _ = DisposeCanceledPeriodAsync(period, period.CancelAsync());
    }

    private async Task DisposeCanceledPeriodAsync(CancellationTokenSource period, Task cancellation)
    {
        try
        {
            await cancellation;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Capture cancellation callback failed ({ExceptionType}).", ex.GetType().Name);
        }
        finally
        {
            period.Dispose();
        }
    }

    private async Task DisposeCoreAsync(Task stopSources)
    {
        var consumer = _consumerTask ?? Task.CompletedTask;
        if (!await WaitForShutdownAsync(consumer, _drainTimeout, "drain") || _consumerTask is null)
        {
            lock (_sync)
            {
                _abandonDrain = true;
                while (_dataChannel.Reader.TryRead(out var queued))
                {
                    _controlAudit.RecordGap(CaptureGapMetadata.Shutdown, queued.Sample.Timestamp);
                }

                Interlocked.Exchange(ref _queuedMediaBytes, 0);

                if (_inFlight is { } inFlight)
                {
                    _controlAudit.RecordGap(CaptureGapMetadata.ShutdownUnconfirmed, inFlight.Sample.Timestamp);
                }

                _controlInFlight?.Ack.TrySetCanceled();
                while (_controls.TryDequeue(out var control))
                {
                    control.Ack.TrySetCanceled();
                }
            }
        }

        var stopConsumer = _consumerCts.CancelAsync();
        var stopDiagnostics = _diagnosticCts.CancelAsync();
        var sourceTasks = Task.WhenAll(_sourceTasks.Append(stopSources));
        var consumerTasks = Task.WhenAll(consumer, stopConsumer);
        var diagnosticTasks = Task.WhenAll(_diagnosticTask ?? Task.CompletedTask, stopDiagnostics);
        var sourcesStopped = WaitForShutdownAsync(sourceTasks, CleanupTimeout, "sources");
        var consumerStopped = WaitForShutdownAsync(consumerTasks, CleanupTimeout, "consumer");
        var diagnosticsStopped = WaitForShutdownAsync(diagnosticTasks, CleanupTimeout, "diagnostics");
        await Task.WhenAll(sourcesStopped, consumerStopped, diagnosticsStopped);

        if (sourceTasks.IsCompleted)
        {
            _sourceCts.Dispose();
        }

        if (consumerTasks.IsCompleted)
        {
            _consumerCts.Dispose();
        }

        if (diagnosticTasks.IsCompleted)
        {
            _diagnosticCts.Dispose();
        }

        var finalDiagnostics = diagnosticTasks.IsCompleted
            ? FlushGapsAtShutdownAsync()
            : Task.CompletedTask;
        var adapters = _sources.Cast<IAsyncDisposable>()
            .Concat(_screenCapture is null ? [] : [_screenCapture])
            .Distinct(ReferenceEqualityComparer.Instance)
            .Cast<IAsyncDisposable>();
        var disposeAdapters = Task.WhenAll(adapters.Select(adapter => Task.Run(async () => await adapter.DisposeAsync())));
        await Task.WhenAll(finalDiagnostics, WaitForShutdownAsync(disposeAdapters, CleanupTimeout, "adapters"));
    }

    private async Task FlushGapsAtShutdownAsync()
    {
        using var ct = new CancellationTokenSource(CleanupTimeout);
        await WaitForShutdownAsync(Task.Run(() => _controlAudit.FlushGapsAsync(ct.Token)), CleanupTimeout, "gap flush");
    }

    private async Task<bool> WaitForShutdownAsync(Task task, TimeSpan timeout, string phase)
    {
        try
        {
            await task.WaitAsync(timeout);
            return true;
        }
        catch (TimeoutException) when (!task.IsCompleted)
        {
            var metrics = GetMetricsSnapshot();
            _logger.LogWarning(
                "Capture shutdown reached its {Phase} deadline; dropped {Dropped} and unconfirmed {Unconfirmed} samples so far.",
                phase, metrics.DroppedByShutdown, metrics.UnconfirmedAtShutdown);
            _ = task.ContinueWith(static failed => _ = failed.Exception,
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Capture shutdown phase {Phase} failed ({ExceptionType}).", phase, ex.GetType().Name);
            return false;
        }
    }

    private async Task PumpSourceAsync(ICaptureSource source, CaptureContext context, CancellationToken stopToken)
    {
        try
        {
            // 能力只在启动时评估一次会让"用户刚在系统设置里授权"变成"必须重启应用"；
            // 源正常结束（FSEvents 流被回收、X11 连接断开）也不能静默退出。
            // 外层负责重评估与退避重启，内层负责暂停/恢复的轮次切换。
            var capabilityReported = false;
            var restartDelay = TimeSpan.FromSeconds(1);
            while (!stopToken.IsCancellationRequested)
            {
                var capability = source.Capability;
                if (!capability.IsOperational)
                {
                    if (!capabilityReported)
                    {
                        _logger.LogInformation(
                            "Capture source {SourceKind} not operational ({Status}); re-checking every {Seconds}s.",
                            source.Kind,
                            capability.Status,
                            (int)CapabilityRecheckInterval.TotalSeconds);
                        capabilityReported = true;
                    }

                    await Task.Delay(CapabilityRecheckInterval, stopToken);
                    continue;
                }

                capabilityReported = false;

                while (true)
                {
                    CancellationToken period;
                    Task? resume;
                    lock (_sync)
                    {
                        if (_stopping)
                        {
                            return;
                        }

                        period = _isPaused ? default : _capturePeriod.Token;
                        resume = _resumeSignal?.Task;
                    }

                    if (resume is not null)
                    {
                        await resume.WaitAsync(stopToken);
                        continue;
                    }

                    try
                    {
                        period.ThrowIfCancellationRequested();
                        await foreach (var sample in source.CaptureAsync(context, period).WithCancellation(period))
                        {
                            period.ThrowIfCancellationRequested();
                            await SubmitSampleAsync(sample, period, period);
                        }

                        if (!period.IsCancellationRequested)
                        {
                            // 源在未取消的情况下结束，等于采集已停：记缺口并按退避重启。
                            RecordSourceFailure(
                                source.Kind,
                                new InvalidOperationException("capture source ended without cancellation"));
                            await Task.Delay(restartDelay, stopToken);
                            restartDelay = TimeSpan.FromTicks(
                                Math.Min(restartDelay.Ticks * 2, CapabilityRecheckInterval.Ticks));
                            break;
                        }
                    }
                    catch (OperationCanceledException) when (period.IsCancellationRequested)
                    {
                        // 每个源旧轮次退出后才可启动新轮次，不接收取消后迟到的样本。
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            RecordSourceFailure(source.Kind, ex);
        }
    }

    private void RecordSourceFailure(SourceKind kind, Exception ex)
    {
        _controlAudit.RecordGap(CaptureGapMetadata.SourceFailure, _clock.Now());
        _logger.LogWarning("Capture source {SourceKind} failed ({ExceptionType}).", kind, ex.GetType().Name);
        NotifyMetrics();
    }

    private async Task RunConsumerLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            ControlCommand? control;
            QueuedSample? data = null;
            lock (_sync)
            {
                if (_abandonDrain)
                {
                    return;
                }

                if (_controls.TryDequeue(out control))
                {
                    _controlInFlight = control;
                }
                else if (_dataChannel.Reader.TryRead(out data))
                {
                    _inFlight = data;
                }
                else if (_stopping)
                {
                    return;
                }
            }

            if (control is not null)
            {
                await ExecuteControlCommandAsync(control, ct);
                lock (_sync)
                {
                    _controlInFlight = null;
                }
            }
            else if (data is not null)
            {
                await ProcessSampleSafeAsync(data, ct);
            }
            else
            {
                await _work.Reader.ReadAsync(ct);
            }
        }
    }

    private async Task ExecuteControlCommandAsync(ControlCommand command, CancellationToken ct)
    {
        try
        {
            if (command.Action is { } action)
            {
                if (await _controlAudit.PersistAsync(action, command.Timestamp!, ct))
                {
                    Interlocked.Increment(ref _persistedEvents);
                }
            }
            else
            {
                _blacklistPolicy.UpdateCustomPatterns(command.Patterns!);
            }

            Interlocked.Increment(ref _controlCommandsProcessed);
            command.Ack.TrySetResult();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            command.Ack.TrySetCanceled(ct);
        }
        catch (Exception ex)
        {
            command.Ack.TrySetException(ex);
        }

        NotifyMetrics();
    }

    private async Task ProcessSampleSafeAsync(QueuedSample data, CancellationToken ct)
    {
        CaptureSampleOutcome outcome;
        try
        {
            outcome = await _sampleProcessor.ProcessAsync(data.Sample, data.Period, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Capture sample processing failed ({ExceptionType}).", ex.GetType().Name);
            outcome = CaptureSampleOutcome.Failed;
        }

        var releasedBytes = data.Sample.RawMediaBytes?.Length ?? 0;
        if (releasedBytes > 0)
        {
            Interlocked.Add(ref _queuedMediaBytes, -releasedBytes);
        }

        lock (_sync)
        {
            _inFlight = null;
            switch (outcome)
            {
                case CaptureSampleOutcome.Persisted:
                    Interlocked.Increment(ref _persistedEvents);
                    break;
                case CaptureSampleOutcome.SkippedBlacklist:
                    Interlocked.Increment(ref _droppedByBlacklist);
                    break;
                case CaptureSampleOutcome.CoalescedDuplicate:
                    Interlocked.Increment(ref _coalescedDuplicateFrames);
                    break;
                case CaptureSampleOutcome.Failed:
                    _controlAudit.RecordGap(CaptureGapMetadata.PersistenceFailure, data.Sample.Timestamp);
                    break;
            }
        }

        NotifyMetrics();
    }

    private void NotifyMetrics()
    {
        var handlers = MetricsUpdated;
        if (handlers is null)
        {
            return;
        }

        try
        {
            handlers.Invoke(this, GetMetricsSnapshot());
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Capture metrics observer failed ({ExceptionType}).", ex.GetType().Name);
        }
    }
}
