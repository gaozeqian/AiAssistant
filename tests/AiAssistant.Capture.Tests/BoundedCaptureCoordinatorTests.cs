using AiAssistant.Application.Policies;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiAssistant.Capture.Tests;

[Trait("Category", "Unit")]
public sealed class BoundedCaptureCoordinatorTests
{
    private sealed class FakeClock(DateTimeOffset initialUtc) : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = initialUtc;
        public TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class InMemoryEventRepository : IEventRepository
    {
        private readonly List<ActivityEvent> _events = [];
        private readonly Lock _sync = new();
        public TimeSpan SimulatedWriteDelay { get; set; } = TimeSpan.Zero;

        public IReadOnlyList<ActivityEvent> Snapshot()
        {
            lock (_sync)
            {
                return _events.ToArray();
            }
        }

        public async Task AppendBatchAsync(IReadOnlyList<ActivityEvent> events, CancellationToken ct)
        {
            if (SimulatedWriteDelay > TimeSpan.Zero)
            {
                await Task.Delay(SimulatedWriteDelay, ct);
            }

            lock (_sync)
            {
                _events.AddRange(events);
            }
        }

        public Task AppendWithMediaBatchAsync(IReadOnlyList<EventWithMediaWrite> items, CancellationToken ct) =>
            AppendBatchAsync(items.Select(i => i.Event).ToArray(), ct);

        public async IAsyncEnumerable<ActivityEvent> QueryAsync(
            EventQuery query,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            foreach (var ev in Snapshot())
            {
                ct.ThrowIfCancellationRequested();
                yield return ev;
            }
        }

        public Task<ActivityEvent?> GetByIdAsync(string eventId, CancellationToken ct) =>
            Task.FromResult(Snapshot().FirstOrDefault(e => e.Id == eventId));

        public Task<IReadOnlyList<DateOnly>> ListActiveDatesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DateOnly>>(Snapshot().Select(e => e.Timestamp.LocalDate).Distinct().ToArray());

        public Task<bool> DeleteEventAsync(string eventId, CancellationToken ct) => Task.FromResult(false);
        public Task<int> PurgeDateAsync(DateOnly localDate, CancellationToken ct) => Task.FromResult(0);
    }

    private sealed class FakeTextExtractor : ITextExtractor
    {
        public CapabilityState AccessibilityCapability => CapabilityState.Supported(CapabilityKind.AccessibilityText, "FakeUIA");
        public CapabilityState OcrCapability => CapabilityState.Supported(CapabilityKind.Ocr, "FakeOCR");

        public Task<ExtractedTextResult> ExtractAsync(TextExtractionRequest request, CancellationToken ct) =>
            Task.FromResult(new ExtractedTextResult($"Extracted:{request.WindowTitle}", TextExtractionMethod.AccessibilityTree, 0.99));
    }

    /// <summary>Always slower than the configured timeout, so every attempt is cancelled mid-flight.</summary>
    private sealed class SlowTextExtractor(TimeSpan delay) : ITextExtractor
    {
        private int _callCount;

        public int CallCount => Volatile.Read(ref _callCount);

        public CapabilityState AccessibilityCapability => CapabilityState.Supported(CapabilityKind.AccessibilityText, "slow");

        public CapabilityState OcrCapability => CapabilityState.Supported(CapabilityKind.Ocr, "slow");

        public async Task<ExtractedTextResult> ExtractAsync(TextExtractionRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref _callCount);
            await Task.Delay(delay, ct);
            return new ExtractedTextResult("slow text", TextExtractionMethod.SystemOcr, 0.50);
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly List<string> _warnings = [];

        public IReadOnlyList<string> Warnings
        {
            get
            {
                lock (_warnings)
                {
                    return _warnings.ToArray();
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Warning)
            {
                return;
            }

            lock (_warnings)
            {
                _warnings.Add(formatter(state, exception));
            }
        }
    }

    [Fact]
    public async Task PauseBlacklistAndDuplicateCoalescing_ObeyPrivacyAndNoBackfillRules()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 20, 1, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryEventRepository();
        var policy = new PrivacyBlacklistPolicy();
        var options = new CapturePipelineOptions
        {
            BoundedQueueCapacity = 16,
            DuplicateCoalesceWindow = TimeSpan.FromSeconds(10)
        };

        await using var coordinator = new BoundedCaptureCoordinator(
            [],
            new FakeTextExtractor(),
            repo,
            policy,
            clock,
            options,
            NullLogger<BoundedCaptureCoordinator>.Instance);

        await coordinator.StartAsync(CancellationToken.None);

        // 1. Submit duplicate frames (Hamming distance <= 5) -> second must coalesce
        var ts1 = ((IClock)clock).Now();
        await coordinator.SubmitSampleAsync(
            new CapturedSample(ts1, SourceKind.ScreenFrame, "Code", "Main.cs", PerceptualHash: 0b1010_0000UL),
            CancellationToken.None);

        clock.UtcNow = clock.UtcNow.AddSeconds(2);
        await coordinator.SubmitSampleAsync(
            new CapturedSample(((IClock)clock).Now(), SourceKind.ScreenFrame, "Code", "Main.cs", PerceptualHash: 0b1010_0001UL),
            CancellationToken.None);

        // 2. Submit blacklisted app -> must drop immediately
        await coordinator.SubmitSampleAsync(
            new CapturedSample(((IClock)clock).Now(), SourceKind.WindowActivity, "1Password", "Master Vault"),
            CancellationToken.None);

        await WaitUntilAsync(() =>
        {
            var metrics = coordinator.GetMetricsSnapshot();
            return metrics.PersistedEvents >= 1 &&
                   metrics.CoalescedDuplicateFrames >= 1 &&
                   metrics.DroppedByBlacklist >= 1;
        });
        Assert.Equal(1, coordinator.GetMetricsSnapshot().CoalescedDuplicateFrames);
        Assert.Equal(1, coordinator.GetMetricsSnapshot().DroppedByBlacklist);

        // 3. Pause -> events during pause are dropped, and late pre-resume frames are NOT backfilled after Resume
        await coordinator.PauseAsync("User break", CancellationToken.None);
        var pausedSampleTime = ((IClock)clock).Now();
        await coordinator.SubmitSampleAsync(
            new CapturedSample(pausedSampleTime, SourceKind.WindowActivity, "Browser", "During Pause"),
            CancellationToken.None);

        clock.UtcNow = clock.UtcNow.AddMinutes(5);
        await coordinator.ResumeAsync(CancellationToken.None);

        // Attempt to submit a stale sample whose timestamp was inside the paused interval -> must NOT backfill
        await coordinator.SubmitSampleAsync(
            new CapturedSample(pausedSampleTime, SourceKind.WindowActivity, "Browser", "Late Stale Frame From Pause"),
            CancellationToken.None);

        // Submit fresh post-resume event -> must persist
        clock.UtcNow = clock.UtcNow.AddSeconds(1);
        await coordinator.SubmitSampleAsync(
            new CapturedSample(((IClock)clock).Now(), SourceKind.WindowActivity, "Code", "After Resume"),
            CancellationToken.None);

        await WaitUntilAsync(() => repo.Snapshot().Any(e => e.WindowTitle == "After Resume"));

        var titles = repo.Snapshot().Select(e => e.WindowTitle).ToArray();
        Assert.Contains("Main.cs", titles);
        Assert.Contains("CapturePaused", titles);
        Assert.Contains("CaptureResumed", titles);
        Assert.Contains("After Resume", titles);
        Assert.DoesNotContain("Master Vault", titles);
        Assert.DoesNotContain("During Pause", titles);
        Assert.DoesNotContain("Late Stale Frame From Pause", titles);
    }

    [Fact]
    public async Task OverloadBackpressure_CapsQueueDepth_AndNeverStarvesControlCommands()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 20, 2, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryEventRepository
        {
            SimulatedWriteDelay = TimeSpan.FromMilliseconds(35)
        };

        await using var coordinator = new BoundedCaptureCoordinator(
            [],
            new FakeTextExtractor(),
            repo,
            new PrivacyBlacklistPolicy(),
            clock,
            new CapturePipelineOptions { BoundedQueueCapacity = 4 },
            NullLogger<BoundedCaptureCoordinator>.Instance);

        await coordinator.StartAsync(CancellationToken.None);

        // Flood 40 distinct samples into a capacity-4 bounded channel
        for (var i = 0; i < 40; i++)
        {
            clock.UtcNow = clock.UtcNow.AddMilliseconds(50);
            await coordinator.SubmitSampleAsync(
                new CapturedSample(((IClock)clock).Now(), SourceKind.WindowActivity, "App", $"Doc-{i}"),
                CancellationToken.None);
        }

        var midSnapshot = coordinator.GetMetricsSnapshot();
        Assert.True(midSnapshot.QueuedDataItems <= 4);
        Assert.True(midSnapshot.DroppedByOverload > 0);

        // High-priority control command (Pause) must complete promptly even while consumer was busy!
        using var pauseCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await coordinator.PauseAsync("Emergency pause under load", pauseCts.Token);

        Assert.True(coordinator.IsPaused);
        Assert.True(coordinator.GetMetricsSnapshot().ControlCommandsProcessed >= 1);
    }

    [Fact]
    public async Task EnrichmentFailure_DoesNotBlockRawEventPersistence()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 20, 3, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryEventRepository();
        await using var coordinator = new BoundedCaptureCoordinator(
            [],
            new FakeTextExtractor(),
            repo,
            new PrivacyBlacklistPolicy(),
            clock,
            new CapturePipelineOptions { BoundedQueueCapacity = 4 },
            NullLogger<BoundedCaptureCoordinator>.Instance,
            enrichmentPipeline: new ThrowingEnrichmentPipeline());

        await coordinator.StartAsync(CancellationToken.None);
        await coordinator.SubmitSampleAsync(
            new CapturedSample(
                ((IClock)clock).Now(),
                SourceKind.WindowActivity,
                "Editor",
                "Raw event survives",
                ExtractedText: "raw captured text"),
            CancellationToken.None);

        await WaitUntilAsync(() => repo.Snapshot().Count == 1);
        var persisted = Assert.Single(repo.Snapshot());
        Assert.Equal("Raw event survives", persisted.WindowTitle);
        Assert.Equal("raw captured text", persisted.ExtractedText);
    }

    private sealed class ThrowingEnrichmentPipeline : IEventEnrichmentPipeline
    {
        public Task<ActivityEvent> EnrichAsync(EventProcessingRequest request, CancellationToken ct) =>
            throw new InvalidOperationException("preprocessing unavailable");
    }

    [Fact]
    public async Task Deduplication_KeepsAPerDisplayBaseline_SoInterleavedMonitorsDoNotOverwriteEachOther()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 20, 4, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryEventRepository();
        await using var coordinator = new BoundedCaptureCoordinator(
            [],
            new FakeTextExtractor(),
            repo,
            new PrivacyBlacklistPolicy(),
            clock,
            new CapturePipelineOptions { BoundedQueueCapacity = 8, DuplicateCoalesceWindow = TimeSpan.FromSeconds(10) },
            NullLogger<BoundedCaptureCoordinator>.Instance);

        await coordinator.StartAsync(CancellationToken.None);

        await coordinator.SubmitSampleAsync(DisplaySample(clock, "DISPLAY1", "显示器 A", 0b1010_0000UL), CancellationToken.None);
        await coordinator.SubmitSampleAsync(DisplaySample(clock, "DISPLAY2", "显示器 B", 0b1100_0000UL), CancellationToken.None);

        clock.UtcNow = clock.UtcNow.AddSeconds(2);
        // 与显示器 A 的上一帧仅差 1 bit：必须和 A 自己的基线比较，而不是被 B 覆盖后的那一刻。
        await coordinator.SubmitSampleAsync(DisplaySample(clock, "DISPLAY1", "显示器 A", 0b1010_0001UL), CancellationToken.None);

        await WaitUntilAsync(() =>
        {
            var metrics = coordinator.GetMetricsSnapshot();
            return metrics.PersistedEvents >= 2 && metrics.CoalescedDuplicateFrames >= 1;
        });

        var titles = repo.Snapshot().Select(evt => evt.WindowTitle).ToArray();
        Assert.Equal(1, titles.Count(title => title == "显示器 A"));
        Assert.Equal(1, titles.Count(title => title == "显示器 B"));
    }

    [Fact]
    public async Task TextExtraction_StopsForTheRestOfTheRound_WhenTheRoundBudgetIsSpent()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 20, 5, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryEventRepository();
        var extractor = new SlowTextExtractor(TimeSpan.FromMilliseconds(500));
        var logger = new CapturingLogger<BoundedCaptureCoordinator>();
        await using var coordinator = new BoundedCaptureCoordinator(
            [],
            extractor,
            repo,
            new PrivacyBlacklistPolicy(),
            clock,
            new CapturePipelineOptions
            {
                BoundedQueueCapacity = 8,
                TextExtractionTimeout = TimeSpan.FromSeconds(2),
                CaptureRoundTextBudget = TimeSpan.FromMilliseconds(200)
            },
            logger);

        await coordinator.StartAsync(CancellationToken.None);

        // 一轮三块屏：第一块就吃满 200ms 的轮次预算，剩下两块只存图不提取。
        var roundA = Guid.NewGuid().ToString("N");
        await coordinator.SubmitSampleAsync(DisplaySample(clock, "DISPLAY1", "显示器 A", 1UL, roundA), CancellationToken.None);
        await coordinator.SubmitSampleAsync(DisplaySample(clock, "DISPLAY2", "显示器 B", 2UL, roundA), CancellationToken.None);
        await coordinator.SubmitSampleAsync(DisplaySample(clock, "DISPLAY3", "显示器 C", 3UL, roundA), CancellationToken.None);

        await WaitUntilAsync(() => repo.Snapshot().Count == 3);
        Assert.Equal(1, extractor.CallCount);
        Assert.All(repo.Snapshot(), evt => Assert.Null(evt.ExtractedText));

        // 新一轮预算重新计时：新轮次的第一块屏仍会尝试提取。
        var roundB = Guid.NewGuid().ToString("N");
        await coordinator.SubmitSampleAsync(DisplaySample(clock, "DISPLAY4", "显示器 D", 4UL, roundB), CancellationToken.None);
        await WaitUntilAsync(() => repo.Snapshot().Count == 4);
        Assert.Equal(2, extractor.CallCount);

        // 超时仍然可见，但一轮只有一次，不再是每帧两条路径各刷一遍。
        Assert.Equal(2, logger.Warnings.Count(message => message.Contains("Text extraction timed out", StringComparison.Ordinal)));
    }

    private static CapturedSample DisplaySample(
        FakeClock clock,
        string displayId,
        string title,
        ulong hash,
        string? roundId = null) =>
        new(
            ((IClock)clock).Now(),
            SourceKind.ScreenFrame,
            "Desktop",
            title,
            PerceptualHash: hash,
            Metadata: new Dictionary<string, string> { [ScreenCaptureMetadata.DisplayId] = displayId },
            CaptureRoundId: roundId);

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!predicate())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
            {
                throw new TimeoutException("Condition was not met within timeout.");
            }

            await Task.Delay(20);
        }
    }
}
