using System.Globalization;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Configuration;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using Microsoft.Extensions.Logging;

namespace AiAssistant.Processing;

/// <summary>
/// Explicit opt-in for meeting audio transcription. Microphone capture only runs while the service is
/// started, and every transcript is redacted before it reaches the encrypted store.
/// </summary>
public sealed class MeetingTranscriptionOptions
{
    public static MeetingTranscriptionOptions Disabled { get; } = new();

    /// <summary>
    /// Settable because the desktop「隐私与控制」page switches the channel at runtime; the service reads
    /// it on every start, so flipping it without calling the service changes nothing on its own.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>Segments shorter than this are treated as noise and dropped.</summary>
    public TimeSpan MinSegment { get; init; } = TimeSpan.FromSeconds(1.2);

    /// <summary>Upper bound for the stored transcript of one utterance.</summary>
    public int MaxTranscriptChars { get; init; } = 2000;

    public string Language { get; init; } = "zh";
}

/// <summary>
/// Turns microphone audio into searchable evidence: the shared AudioHub stream is segmented by Silero
/// VAD, each utterance is transcribed by the local ASR engine, redacted and stored as a
/// <see cref="SourceKind.MicrophoneAudio"/> event. It shares the hub with the voice session, so the
/// microphone is opened once and closed when both stop listening.
/// </summary>
public sealed class MeetingTranscriptionService : IAsyncDisposable
{
    private const int SampleRateHz = 16_000;
    private const int MinSamples = SampleRateHz; // 1 second; a shorter utterance cannot decode reliably

    private readonly IAudioHub _audioHub;
    private readonly IVadSegmenter _vad;
    private readonly IAsrEngine _asr;
    private readonly IEventRepository _repository;
    private readonly ITextRedactor _redactor;
    private readonly IClock _clock;
    private readonly MeetingTranscriptionOptions _options;
    private readonly ILogger<MeetingTranscriptionService> _logger;
    private readonly ICaptureCoordinator? _captureCoordinator;
    private readonly Lock _sync = new();
    private CancellationTokenSource? _cts;
    private Task? _runTask;
    private string? _lastTranscript;
    private long _persistedSegments;
    private bool _disposed;

    public MeetingTranscriptionService(
        IAudioHub audioHub,
        IVadSegmenter vad,
        IAsrEngine asr,
        IEventRepository repository,
        ITextRedactor redactor,
        IClock clock,
        MeetingTranscriptionOptions options,
        ILogger<MeetingTranscriptionService> logger,
        ICaptureCoordinator? captureCoordinator = null)
    {
        ArgumentNullException.ThrowIfNull(audioHub);
        ArgumentNullException.ThrowIfNull(vad);
        ArgumentNullException.ThrowIfNull(asr);
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(redactor);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _audioHub = audioHub;
        _vad = vad;
        _asr = asr;
        _repository = repository;
        _redactor = redactor;
        _clock = clock;
        _options = options;
        _logger = logger;
        _captureCoordinator = captureCoordinator;
    }

    public bool IsRunning
    {
        get
        {
            lock (_sync)
            {
                return _runTask is not null;
            }
        }
    }

    public long PersistedSegments => Interlocked.Read(ref _persistedSegments);

    public CapabilityState Capability
    {
        get
        {
            if (!_options.Enabled)
            {
                return CapabilityState.Degraded(
                    CapabilityKind.AudioCapture,
                    "会议转录未启用（默认关闭）",
                    $"可在「隐私与控制」页开启，或设置 {EnvironmentNames.MeetingTranscription}=true 后重启。");
            }

            if (!_audioHub.Capability.IsOperational)
            {
                return _audioHub.Capability;
            }

            if (!_vad.Capability.IsOperational)
            {
                return CapabilityState.Degraded(
                    CapabilityKind.AudioCapture,
                    "会议转录缺少语音活动检测模型",
                    "请安装 silero_vad.onnx 后点击「重新检查」。");
            }

            if (!_asr.Capability.IsOperational)
            {
                return _asr.Capability;
            }

            return CapabilityState.Supported(
                CapabilityKind.AudioCapture,
                IsRunning ? "会议转录运行中（本机 ASR）" : "会议转录已启用，等待启动");
        }
    }

    public Task StartAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        if (!_options.Enabled)
        {
            _logger.LogInformation("Meeting transcription is disabled; microphone stays closed.");
            return Task.CompletedTask;
        }

        lock (_sync)
        {
            if (_runTask is not null)
            {
                return Task.CompletedTask;
            }

            _cts = new CancellationTokenSource();
            _runTask = Task.Run(() => RunAsync(_cts.Token), CancellationToken.None);
        }

        _logger.LogInformation("Meeting transcription started; microphone is shared with the voice session.");
        return Task.CompletedTask;
    }

    /// <summary>
    /// Applies the desktop switch in one step: the flag and the microphone subscription always move
    /// together, so a disabled service can never keep the shared audio hub open on its own.
    /// </summary>
    public async Task SetEnabledAsync(bool enabled, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _options.Enabled = enabled;
        if (enabled)
        {
            await StartAsync(ct);
            return;
        }

        await StopAsync(ct);
        _logger.LogInformation("Meeting transcription disabled; microphone subscription released.");
    }

    public async Task StopAsync(CancellationToken ct)
    {
        Task? runTask;
        CancellationTokenSource? cts;
        lock (_sync)
        {
            runTask = _runTask;
            cts = _cts;
            _runTask = null;
            _cts = null;
        }

        if (cts is null)
        {
            return;
        }

        await cts.CancelAsync();
        if (runTask is not null)
        {
            try
            {
                await runTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
            }
            catch (TimeoutException ex)
            {
                // Native VAD/ASR cannot always be interrupted; never block application shutdown.
                AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                    "Processing.MeetingTranscriptionService.StopAsync",
                    ex);
            }
            catch (OperationCanceledException ex)
            {
                AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                    "Processing.MeetingTranscriptionService.StopAsync",
                    ex);
            }
        }

        cts.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopAsync(CancellationToken.None);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var frame in _audioHub.SubscribeAsync(new AudioSubscription("meeting-transcription"), ct))
            {
                if (frame.SampleRateHz != SampleRateHz)
                {
                    continue;
                }

                foreach (var segment in _vad.Accept(frame))
                {
                    await PersistSegmentAsync(segment, ct);
                }
            }
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            // Normal stop.
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                "Processing.MeetingTranscriptionService.RunAsync",
                ex);
        }
        catch (Exception ex)
        {
            // Privacy: log the exception type only, never transcript content.
            _logger.LogWarning("Meeting transcription stopped with {ExceptionType}.", ex.GetType().Name);
        }
        finally
        {
            // Bound the drain: native ASR cannot always be interrupted, and shutdown must not wait on it.
            using var flushCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                foreach (var segment in _vad.Flush())
                {
                    await PersistSegmentAsync(segment, flushCts.Token);
                }
            }
            catch (Exception ex)
            {
                AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                    "Processing.MeetingTranscriptionService.RunAsync",
                    ex);
            }
        }
    }

    private async Task PersistSegmentAsync(VadSegment segment, CancellationToken ct)
    {
        // Pausing capture must stop every evidence channel; skip before spending ASR time.
        if (_captureCoordinator?.IsPaused == true)
        {
            return;
        }

        if (segment.Samples.Length < MinSamples ||
            segment.End - segment.Start < _options.MinSegment)
        {
            return;
        }

        AudioTranscriptionResult result;
        try
        {
            result = await _asr.TranscribeAsync(
                new AudioTranscriptionRequest(segment.Samples, SampleRateHz, _options.Language),
                ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Meeting segment transcription degraded with {ExceptionType}.", ex.GetType().Name);
            return;
        }

        var text = result.Text.Trim();
        if (text.Length < 2)
        {
            return;
        }

        if (text.Length > _options.MaxTranscriptChars)
        {
            text = text[.._options.MaxTranscriptChars];
        }

        text = _redactor.Redact(text).Text.Trim();
        if (text.Length < 2 || string.Equals(text, _lastTranscript, StringComparison.Ordinal))
        {
            // Silence often decodes to the same filler phrase; keep one copy instead of hundreds.
            return;
        }

        _lastTranscript = text;
        var now = _clock.Now();
        var durationSeconds = Math.Round((segment.End - segment.Start).TotalSeconds, 1);
        var activityEvent = new ActivityEvent(
            StableId.NewEventId(now.OccurredAtUtc),
            now,
            SourceKind.MicrophoneAudio,
            "会议转录",
            string.Create(CultureInfo.InvariantCulture, $"语音片段 {durationSeconds:0.0}s"),
            extractedText: text,
            metadata: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["audio.source"] = "meeting-transcription",
                ["audio.duration_seconds"] = durationSeconds.ToString("0.0", CultureInfo.InvariantCulture),
                ["audio.language"] = _options.Language,
                ["processing.asr_model"] = result.ModelVersion,
                ["processing.asr_confidence"] = result.Confidence.ToString("F3", CultureInfo.InvariantCulture),
                ["capture.trigger"] = "meeting-audio"
            });

        try
        {
            await _repository.AppendWithMediaBatchAsync([new EventWithMediaWrite(activityEvent)], ct);
            Interlocked.Increment(ref _persistedSegments);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Meeting segment was not persisted ({ExceptionType}).", ex.GetType().Name);
        }
    }
}
