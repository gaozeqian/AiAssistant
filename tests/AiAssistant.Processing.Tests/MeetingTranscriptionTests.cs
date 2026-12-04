using System.Runtime.CompilerServices;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiAssistant.Processing.Tests;

/// <summary>
/// Contract for the opt-in meeting transcription pipeline: VAD segments become redacted
/// <see cref="SourceKind.MicrophoneAudio"/> events, repeats collapse, and the disabled service never
/// subscribes to the microphone.
/// </summary>
[Trait("Category", "Unit")]
public sealed class MeetingTranscriptionTests
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 4, 2, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Segment_IsTranscribedRedactedAndPersisted()
    {
        var repository = new RecordingEventRepository();
        var segment = NewSegment(seconds: 1.5f);
        await using var service = CreateService(
            repository,
            new ScriptedAudioHub(Frame()),
            new ScriptedVad([segment]),
            new ScriptedAsr("讨论 secret 项目进度"),
            new ReplacingRedactor("secret", "[redacted]"));

        await service.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => repository.Events.Count == 1);

        var stored = Assert.Single(repository.Events);
        Assert.Equal(SourceKind.MicrophoneAudio, stored.Source);
        Assert.Equal("会议转录", stored.AppName);
        Assert.Equal("讨论 [redacted] 项目进度", stored.ExtractedText);
        Assert.Equal("meeting-transcription", stored.Metadata["audio.source"]);
        Assert.Equal("meeting-audio", stored.Metadata["capture.trigger"]);
        Assert.Equal("fake-asr-v1", stored.Metadata["processing.asr_model"]);
        Assert.Equal(1, service.PersistedSegments);

        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task RepeatedTranscript_IsStoredOnce()
    {
        var repository = new RecordingEventRepository();
        var segment = NewSegment(seconds: 1.5f);
        await using var service = CreateService(
            repository,
            new ScriptedAudioHub(Frame()),
            new ScriptedVad([segment, segment]),
            new ScriptedAsr("谢谢观看"),
            new ReplacingRedactor("x", "y"));

        await service.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => repository.Events.Count >= 1);
        await Task.Delay(100);
        await service.StopAsync(CancellationToken.None);

        Assert.Single(repository.Events);
    }

    [Fact]
    public async Task ShortSegment_IsDroppedBeforeTranscription()
    {
        var repository = new RecordingEventRepository();
        var asr = new ScriptedAsr("noise");
        await using var service = CreateService(
            repository,
            new ScriptedAudioHub(Frame()),
            new ScriptedVad([NewSegment(seconds: 0.2f)]),
            asr,
            new ReplacingRedactor("x", "y"));

        await service.StartAsync(CancellationToken.None);
        await Task.Delay(150);
        await service.StopAsync(CancellationToken.None);

        Assert.Empty(repository.Events);
        Assert.Equal(0, asr.Calls);
    }

    [Fact]
    public async Task DisabledService_DoesNotSubscribeToMicrophone()
    {
        var hub = new ScriptedAudioHub(Frame());
        var repository = new RecordingEventRepository();
        await using var service = new MeetingTranscriptionService(
            hub,
            new ScriptedVad([NewSegment(seconds: 1.5f)]),
            new ScriptedAsr("ignored"),
            repository,
            new ReplacingRedactor("x", "y"),
            new SystemClock(),
            MeetingTranscriptionOptions.Disabled,
            NullLogger<MeetingTranscriptionService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await Task.Delay(100);
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(0, hub.SubscribeCalls);
        Assert.Empty(repository.Events);
        Assert.Equal(CapabilityStatus.Degraded, service.Capability.Status);
    }

    [Fact]
    public async Task PausedCapture_DropsSegmentsBeforeTranscription()
    {
        var repository = new RecordingEventRepository();
        var asr = new ScriptedAsr("讨论项目进度");
        await using var service = new MeetingTranscriptionService(
            new ScriptedAudioHub(Frame()),
            new ScriptedVad([NewSegment(seconds: 1.5f)]),
            asr,
            repository,
            new ReplacingRedactor("x", "y"),
            new SystemClock(),
            new MeetingTranscriptionOptions { Enabled = true },
            NullLogger<MeetingTranscriptionService>.Instance,
            new PausedCaptureCoordinator());

        await service.StartAsync(CancellationToken.None);
        await Task.Delay(150);
        await service.StopAsync(CancellationToken.None);

        Assert.Empty(repository.Events);
        Assert.Equal(0, asr.Calls);
    }

    [Fact]
    public async Task DesktopSwitch_StartsAndStopsTheMicrophoneSubscriptionAtRuntime()
    {
        var repository = new RecordingEventRepository();
        var hub = new ScriptedAudioHub(Frame());
        await using var service = new MeetingTranscriptionService(
            hub,
            new ScriptedVad([NewSegment(seconds: 1.5f)]),
            new ScriptedAsr("讨论项目进度"),
            repository,
            new ReplacingRedactor("x", "y"),
            new SystemClock(),
            new MeetingTranscriptionOptions { Enabled = false },
            NullLogger<MeetingTranscriptionService>.Instance);

        // Off at startup: the 「隐私与控制」 switch is the only thing that opens the microphone.
        await service.StartAsync(CancellationToken.None);
        Assert.Equal(0, hub.SubscribeCalls);

        await service.SetEnabledAsync(true, CancellationToken.None);
        Assert.True(service.IsRunning);
        await WaitUntilAsync(() => repository.Events.Count == 1);

        await service.SetEnabledAsync(false, CancellationToken.None);
        Assert.False(service.IsRunning);
        Assert.Equal(CapabilityStatus.Degraded, service.Capability.Status);
    }

    private static MeetingTranscriptionService CreateService(
        RecordingEventRepository repository,
        IAudioHub hub,
        IVadSegmenter vad,
        IAsrEngine asr,
        ITextRedactor redactor) =>
        new(
            hub,
            vad,
            asr,
            repository,
            redactor,
            new SystemClock(),
            new MeetingTranscriptionOptions { Enabled = true },
            NullLogger<MeetingTranscriptionService>.Instance);

    private static AudioFrame Frame() =>
        new(BaseUtc, 16_000, 1, new float[16_000]);

    private static VadSegment NewSegment(float seconds)
    {
        var samples = new float[(int)(16_000 * seconds)];
        return new VadSegment(TimeSpan.Zero, TimeSpan.FromSeconds(seconds), samples);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 3_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.True(predicate(), "Expected the pipeline to persist a segment before timeout.");
    }

    private sealed class ScriptedAudioHub(params AudioFrame[] frames) : IAudioHub
    {
        public int SubscribeCalls { get; private set; }

        public CapabilityState Capability => CapabilityState.Supported(CapabilityKind.AudioCapture, "scripted hub");

        public int ActiveSubscriberCount => 0;

        public async IAsyncEnumerable<AudioFrame> SubscribeAsync(
            AudioSubscription subscription,
            [EnumeratorCancellation] CancellationToken ct)
        {
            SubscribeCalls++;
            await Task.Yield();
            foreach (var frame in frames)
            {
                ct.ThrowIfCancellationRequested();
                yield return frame;
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ScriptedVad(IReadOnlyList<VadSegment> segments) : IVadSegmenter
    {
        public CapabilityState Capability => CapabilityState.Supported(CapabilityKind.AudioCapture, "scripted vad");

        public IReadOnlyList<VadSegment> Accept(AudioFrame frame) => segments;

        public IReadOnlyList<VadSegment> Flush() => [];

        public void Dispose()
        {
        }
    }

    private sealed class ScriptedAsr(string text) : IAsrEngine
    {
        public int Calls { get; private set; }

        public CapabilityState Capability => CapabilityState.Supported(CapabilityKind.AudioCapture, "fake ASR");

        public Task<AudioTranscriptionResult> TranscribeAsync(AudioTranscriptionRequest request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new AudioTranscriptionResult(text, 0.9, "fake-asr-v1"));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ReplacingRedactor(string from, string to) : ITextRedactor
    {
        public TextRedaction Redact(string input) => new(input.Replace(from, to, StringComparison.Ordinal), 0);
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
            [EnumeratorCancellation] CancellationToken ct)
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
