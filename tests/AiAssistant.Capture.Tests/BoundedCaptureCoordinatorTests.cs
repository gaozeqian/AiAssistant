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
        public Func<IReadOnlyList<ActivityEvent>, CancellationToken, Task>? BeforeAppend { get; init; }

        public IReadOnlyList<ActivityEvent> Snapshot()
        {
            lock (_sync)
            {
                return _events.ToArray();
            }
        }

        public async Task AppendBatchAsync(IReadOnlyList<ActivityEvent> events, CancellationToken ct)
        {
            if (BeforeAppend is not null)
            {
                await BeforeAppend(events, ct);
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

    /// <summary>Records which windows were attempted; optionally ignores cancellation like a native OCR call.</summary>
    private sealed class RecordingTextExtractor(TimeSpan delay, bool honorCancellation) : ITextExtractor
    {
        private readonly List<string> _titles = [];
        private int _callCount;

        public int CallCount => Volatile.Read(ref _callCount);

        public IReadOnlyList<string> Titles
        {
            get
            {
                lock (_titles)
                {
                    return _titles.ToArray();
                }
            }
        }

        public CapabilityState AccessibilityCapability => CapabilityState.Supported(CapabilityKind.AccessibilityText, "recording");

        public CapabilityState OcrCapability => CapabilityState.Supported(CapabilityKind.Ocr, "recording");

        public async Task<ExtractedTextResult> ExtractAsync(TextExtractionRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref _callCount);
            lock (_titles)
            {
                _titles.Add(request.WindowTitle);
            }

            await Task.Delay(delay, honorCancellation ? ct : CancellationToken.None);
            ct.ThrowIfCancellationRequested();
            return new ExtractedTextResult($"text:{request.WindowTitle}", TextExtractionMethod.SystemOcr, 0.90);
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
    public async Task BoundedBackpressure_PausePreservesAcceptedSamplesAndRejectsWaiters()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 20, 2, 0, 0, TimeSpan.Zero));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var repo = new InMemoryEventRepository
        {
            BeforeAppend = async (events, ct) =>
            {
                if (events[0].WindowTitle == "inflight")
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(ct);
                }
            }
        };
        await using var coordinator = new BoundedCaptureCoordinator(
            [], new FakeTextExtractor(), repo, new PrivacyBlacklistPolicy(), clock,
            new CapturePipelineOptions { BoundedQueueCapacity = 1, ShutdownDrainTimeout = TimeSpan.FromSeconds(2) },
            NullLogger<BoundedCaptureCoordinator>.Instance);
        var ct = CancellationToken.None;
        await coordinator.StartAsync(ct);
        await coordinator.SubmitSampleAsync(Sample(clock, "inflight"), ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await coordinator.SubmitSampleAsync(Sample(clock, "accepted"), ct);
        var waiting = coordinator.SubmitSampleAsync(Sample(clock, "waiting"), ct);
        Assert.False(waiting.IsCompleted);
        await coordinator.SubmitSampleAsync(Sample(clock, "secret overload title"), ct);
        Assert.Equal(1, coordinator.GetMetricsSnapshot().QueuedDataItems);
        Assert.Equal(1, coordinator.GetMetricsSnapshot().DroppedByOverload);

        var pause = coordinator.PauseAsync("pause", ct);
        Assert.True(coordinator.IsPaused);
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        await coordinator.SubmitSampleAsync(Sample(clock, "paused"), ct);
        clock.UtcNow = clock.UtcNow.AddMinutes(1);
        var resume = coordinator.ResumeAsync(ct);
        release.TrySetResult();
        await Task.WhenAll(pause, resume).WaitAsync(TimeSpan.FromSeconds(5));
        await coordinator.DisposeAsync();

        Assert.Equal(["inflight", "accepted"], repo.Snapshot().Where(e => e.Source != SourceKind.SystemControl).Select(e => e.WindowTitle));
        var accepted = Assert.Single(repo.Snapshot(), e => e.WindowTitle == "accepted");
        Assert.Null(accepted.ExtractedText);
        Assert.Equal(["CapturePaused", "CaptureResumed", "accepted"], repo.Snapshot()
            .Where(e => e.WindowTitle is "CapturePaused" or "CaptureResumed" or "accepted").Select(e => e.WindowTitle));
        AssertGap(repo, CaptureGapMetadata.Overload, 1);
    }

    [Fact]
    public async Task Shutdown_DrainsAcceptedBacklogAndCountsUnacceptedWaiter()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 20, 2, 0, 0, TimeSpan.Zero));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var repo = new InMemoryEventRepository
        {
            BeforeAppend = async (events, ct) =>
            {
                if (events[0].WindowTitle == "first")
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(ct);
                }
            }
        };
        await using var coordinator = new BoundedCaptureCoordinator(
            [], new FakeTextExtractor(), repo, new PrivacyBlacklistPolicy(), clock,
            new CapturePipelineOptions { BoundedQueueCapacity = 2, ShutdownDrainTimeout = TimeSpan.FromSeconds(2) },
            NullLogger<BoundedCaptureCoordinator>.Instance);
        var ct = CancellationToken.None;
        await coordinator.StartAsync(ct);
        await coordinator.SubmitSampleAsync(Sample(clock, "first"), ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await coordinator.SubmitSampleAsync(Sample(clock, "second"), ct);
        await coordinator.SubmitSampleAsync(Sample(clock, "third"), ct);
        var waiting = coordinator.SubmitSampleAsync(Sample(clock, "waiting"), ct);
        Assert.False(waiting.IsCompleted);
        var stop = coordinator.DisposeAsync().AsTask();
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        release.TrySetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(["first", "second", "third"], repo.Snapshot().Where(e => e.Source != SourceKind.SystemControl).Select(e => e.WindowTitle));
        Assert.Equal(0, coordinator.GetMetricsSnapshot().QueuedDataItems);
        Assert.Equal(1, coordinator.GetMetricsSnapshot().DroppedByShutdown);
        Assert.Equal(0, coordinator.GetMetricsSnapshot().UnconfirmedAtShutdown);
        AssertGap(repo, CaptureGapMetadata.Shutdown, 1);
    }

    [Fact]
    public async Task ShutdownDeadline_DistinguishesQueuedLossFromUnconfirmedWrite()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 20, 2, 0, 0, TimeSpan.Zero));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var repo = new InMemoryEventRepository
        {
            BeforeAppend = async (events, _) =>
            {
                if (events[0].WindowTitle == "blocked")
                {
                    entered.TrySetResult();
                    await release.Task;
                }
            }
        };
        await using var coordinator = new BoundedCaptureCoordinator(
            [], new FakeTextExtractor(), repo, new PrivacyBlacklistPolicy(), clock,
            new CapturePipelineOptions { BoundedQueueCapacity = 1, ShutdownDrainTimeout = TimeSpan.FromMilliseconds(100) },
            NullLogger<BoundedCaptureCoordinator>.Instance);
        var ct = CancellationToken.None;
        await coordinator.StartAsync(ct);
        await coordinator.SubmitSampleAsync(Sample(clock, "blocked"), ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await coordinator.SubmitSampleAsync(Sample(clock, "discarded"), ct);
        try
        {
            await coordinator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(6));
            Assert.Equal(1, coordinator.GetMetricsSnapshot().DroppedByShutdown);
            Assert.Equal(1, coordinator.GetMetricsSnapshot().UnconfirmedAtShutdown);
            AssertGap(repo, CaptureGapMetadata.Shutdown, 1);
            AssertGap(repo, CaptureGapMetadata.ShutdownUnconfirmed, 1);
            Assert.DoesNotContain(repo.Snapshot(), e => e.WindowTitle == "discarded");
        }
        finally
        {
            release.TrySetResult();
        }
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

        await WaitUntilAsync(() => repo.Snapshot().Count(evt => evt.Source != SourceKind.SystemControl) == 3);
        Assert.Equal(1, extractor.CallCount);
        Assert.All(repo.Snapshot(), evt => Assert.Null(evt.ExtractedText));

        // 新一轮预算重新计时：新轮次的第一块屏仍会尝试提取。
        var roundB = Guid.NewGuid().ToString("N");
        await coordinator.SubmitSampleAsync(DisplaySample(clock, "DISPLAY4", "显示器 D", 4UL, roundB), CancellationToken.None);
        await WaitUntilAsync(() => repo.Snapshot().Count(evt => evt.Source != SourceKind.SystemControl) == 4);
        Assert.Equal(2, extractor.CallCount);
        Assert.Equal(4, coordinator.GetMetricsSnapshot().FailedTextExtraction);

        // 超时仍然可见，但一轮只有一次，不再是每帧两条路径各刷一遍。
        Assert.Equal(2, logger.Warnings.Count(message => message.Contains("Text extraction timed out", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task TextExtraction_RotatesTheStartingDisplay_WhenTheRoundCannotServeEveryDisplay()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 20, 5, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryEventRepository();
        // 150ms 完成一次提取：单帧预算 200ms 够用，但一轮 400ms 只够服务两块屏。
        var extractor = new RecordingTextExtractor(TimeSpan.FromMilliseconds(150), honorCancellation: true);
        await using var coordinator = new BoundedCaptureCoordinator(
            [],
            extractor,
            repo,
            new PrivacyBlacklistPolicy(),
            clock,
            new CapturePipelineOptions
            {
                BoundedQueueCapacity = 8,
                TextExtractionTimeout = TimeSpan.FromMilliseconds(200),
                CaptureRoundTextBudget = TimeSpan.FromMilliseconds(400)
            },
            NullLogger<BoundedCaptureCoordinator>.Instance);

        await coordinator.StartAsync(CancellationToken.None);

        var hash = 1UL;
        await RunRoundAsync("round-1", "显示器 A", "显示器 B", "显示器 C");
        await RunRoundAsync("round-2", "显示器 A", "显示器 B", "显示器 C");
        await RunRoundAsync("round-3", "显示器 A", "显示器 B", "显示器 C");

        // 一轮 400ms 只够服务两块屏。按到达顺序固定消费预算时，末尾的 C 永远轮不到；
        // 轮转后三轮并集必须覆盖三块屏——这条断言就是原缺陷的回归守卫。
        var attempted = extractor.Titles.Distinct().ToArray();
        Assert.Contains("显示器 A", attempted);
        Assert.Contains("显示器 B", attempted);
        Assert.Contains("显示器 C", attempted);

        async Task RunRoundAsync(string roundId, params string[] titles)
        {
            // 每轮推进时钟，避免与上一轮的同名帧被判为近似重复而合并。
            clock.UtcNow = clock.UtcNow.AddSeconds(11);
            var before = repo.Snapshot().Count(evt => evt.Source != SourceKind.SystemControl);
            foreach (var title in titles)
            {
                await coordinator.SubmitSampleAsync(
                    DisplaySample(clock, title, title, hash++, roundId), CancellationToken.None);
            }

            // 并行跑全量测试时线程池会被占满，等待窗口给足；这里只验证"是否尝试"，不验证耗时。
            await WaitUntilAsync(
                () => repo.Snapshot().Count(evt => evt.Source != SourceKind.SystemControl) == before + titles.Length,
                timeoutMs: 20000);
        }
    }

    /// <summary>
    /// 评审项 [2] 的回归：OCR 适配器不响应取消时，后续帧仍必须各自获得一次尝试。
    /// 采集侧曾经用单飞闸门拦住后续帧，导致一轮 5 帧只有 1 次尝试；原生模型本身由
    /// RapidOcrTextRecognizer 的信号量串行，采集侧不该再丢正文。
    /// </summary>
    [Fact]
    public async Task TextExtraction_UncancellableOcr_StillAttemptsEveryFrameInTheRound()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 20, 5, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryEventRepository();
        // 400ms 才返回且不响应取消，模拟原生 OCR 调用。
        var extractor = new RecordingTextExtractor(TimeSpan.FromMilliseconds(400), honorCancellation: false);
        await using var coordinator = new BoundedCaptureCoordinator(
            [],
            extractor,
            repo,
            new PrivacyBlacklistPolicy(),
            clock,
            new CapturePipelineOptions
            {
                BoundedQueueCapacity = 8,
                TextExtractionTimeout = TimeSpan.FromMilliseconds(200),
                // 2 秒预算远大于 5 帧 × 200ms，慢机器上也不会因为计时抖动少尝试一帧。
                CaptureRoundTextBudget = TimeSpan.FromSeconds(2)
            },
            NullLogger<BoundedCaptureCoordinator>.Instance);

        await coordinator.StartAsync(CancellationToken.None);

        // 一轮 5 帧、3 块屏。
        var frames = new[]
        {
            ("显示器 A", "A1"), ("显示器 B", "B1"), ("显示器 C", "C1"), ("显示器 A", "A2"), ("显示器 B", "B2")
        };
        ulong hash = 1;
        foreach (var (display, title) in frames)
        {
            await coordinator.SubmitSampleAsync(
                DisplaySample(clock, display, title, hash++, "round-slow"), CancellationToken.None);
        }

        await WaitUntilAsync(
            () => repo.Snapshot().Count(evt => evt.Source != SourceKind.SystemControl) == frames.Length,
            timeoutMs: 20000);

        // 5 帧全部被尝试过；每帧都超出 200ms 预算，所以正文仍是 0/5（这是超时口径，不是闸门）。
        Assert.Equal(5, extractor.CallCount);
        Assert.Equal(0, repo.Snapshot().Count(evt =>
            evt.Source != SourceKind.SystemControl && !string.IsNullOrWhiteSpace(evt.ExtractedText)));
    }

    [Fact]
    public void DefaultTextExtractionBudget_CoversMeasuredOcrLatency_AndStaysInsideTheCaptureInterval()
    {
        var options = new CapturePipelineOptions();

        // 热态 1080p 文本页实测约 3.5 秒；上限低于它等于 OCR 兜底永远拿不到正文。
        Assert.True(
            options.TextExtractionTimeout >= TimeSpan.FromSeconds(3.5),
            $"单帧上限 {options.TextExtractionTimeout.TotalSeconds:F1}s 小于实测热态 OCR 延迟 3.5s");
        // 轮次预算必须小于采集间隔，否则一轮提取会跨过下一个采集周期。
        Assert.True(
            options.CaptureRoundTextBudget < options.PeriodicFallbackInterval,
            $"轮次预算 {options.CaptureRoundTextBudget.TotalSeconds:F1}s 不应超过采集间隔 {options.PeriodicFallbackInterval.TotalSeconds:F1}s");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Faults_AreCountedEvenIfDiagnosticWritesFail(bool rejectGapWrites)
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 20, 5, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryEventRepository
        {
            BeforeAppend = (events, _) => events.Any(e => e.WindowTitle == "private failed write" ||
                (rejectGapWrites && e.WindowTitle == CaptureGapMetadata.Title))
                ? throw new IOException("private repository details")
                : Task.CompletedTask
        };
        var logger = new CapturingLogger<BoundedCaptureCoordinator>();
        await using var coordinator = new BoundedCaptureCoordinator(
            [new FaultedSource()], new FailingTextExtractor(), repo, new PrivacyBlacklistPolicy(), clock,
            new CapturePipelineOptions(), logger);
        var ct = CancellationToken.None;
        await coordinator.StartAsync(ct);
        await WaitUntilAsync(() => coordinator.GetMetricsSnapshot().FailedSources == 1);
        await coordinator.SubmitSampleAsync(Sample(clock, "private failed write") with { ExtractedText = "private payload" }, ct);
        await coordinator.SubmitSampleAsync(Sample(clock, "raw survives"), ct);
        await WaitUntilAsync(() => repo.Snapshot().Any(e => e.WindowTitle == "raw survives"));
        await coordinator.DisposeAsync();

        var metrics = coordinator.GetMetricsSnapshot();
        Assert.Equal(1, metrics.FailedPersistence);
        Assert.Equal(1, metrics.FailedSources);
        Assert.Equal(1, metrics.FailedTextExtraction);
        Assert.All(logger.Warnings, warning => Assert.DoesNotContain("private", warning, StringComparison.Ordinal));
        var activity = Assert.Single(repo.Snapshot(), e => e.Source != SourceKind.SystemControl);
        Assert.Equal("raw survives", activity.WindowTitle);
        Assert.Null(activity.ExtractedText);
        if (rejectGapWrites)
        {
            Assert.DoesNotContain(repo.Snapshot(), e => e.WindowTitle == CaptureGapMetadata.Title);
        }
        else
        {
            AssertGap(repo, CaptureGapMetadata.PersistenceFailure, 1);
            AssertGap(repo, CaptureGapMetadata.SourceFailure, 1);
            AssertGap(repo, CaptureGapMetadata.TextExtractionFailure, 1);
        }
    }

    [Fact]
    public async Task Pause_CancelsOldSourceEnumerationAndNeverAcceptsLateOutput()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 20, 5, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryEventRepository();
        var source = new LateSource(clock);
        await using var coordinator = new BoundedCaptureCoordinator(
            [source], new FakeTextExtractor(), repo, new PrivacyBlacklistPolicy(), clock,
            new CapturePipelineOptions { ShutdownDrainTimeout = TimeSpan.FromSeconds(2) },
            NullLogger<BoundedCaptureCoordinator>.Instance);
        var ct = CancellationToken.None;
        await coordinator.StartAsync(ct);
        var oldToken = await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await coordinator.PauseAsync("pause", ct).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(oldToken.IsCancellationRequested);
            clock.UtcNow = clock.UtcNow.AddMinutes(1);
            await coordinator.ResumeAsync(ct).WaitAsync(TimeSpan.FromSeconds(5));
            source.Release.TrySetResult();
            await WaitUntilAsync(() => repo.Snapshot().Any(e => e.WindowTitle == "fresh"));
        }
        finally
        {
            source.Release.TrySetResult();
        }

        Assert.DoesNotContain(repo.Snapshot(), e => e.WindowTitle == "late from old source");
    }

    private sealed class LateSource(FakeClock clock) : ICaptureSource
    {
        private int _runs;
        public TaskCompletionSource<CancellationToken> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SourceKind Kind => SourceKind.WindowActivity;
        public CapabilityState Capability => CapabilityState.Supported(CapabilityKind.WindowActivity, "test");

        public async IAsyncEnumerable<CapturedSample> CaptureAsync(CaptureContext context,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            if (Interlocked.Increment(ref _runs) == 1)
            {
                Started.TrySetResult(ct);
                await Release.Task;
                yield return Sample(clock, "late from old source");
            }
            else
            {
                yield return Sample(clock, "fresh");
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FaultedSource : ICaptureSource
    {
        public SourceKind Kind => SourceKind.FileActivity;
        public CapabilityState Capability => CapabilityState.Supported(CapabilityKind.FileActivity, "test");
        public IAsyncEnumerable<CapturedSample> CaptureAsync(CaptureContext context, CancellationToken ct) =>
            throw new IOException("private source details");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FailingTextExtractor : ITextExtractor
    {
        public CapabilityState AccessibilityCapability => CapabilityState.Supported(CapabilityKind.AccessibilityText, "test");
        public CapabilityState OcrCapability => CapabilityState.Supported(CapabilityKind.Ocr, "test");
        public Task<ExtractedTextResult> ExtractAsync(TextExtractionRequest request, CancellationToken ct) =>
            throw new IOException("private text details");
    }

    private static CapturedSample Sample(FakeClock clock, string title) =>
        new(((IClock)clock).Now(), SourceKind.WindowActivity, "App", title);

    private static void AssertGap(InMemoryEventRepository repo, string reason, long count)
    {
        var gap = Assert.Single(repo.Snapshot(), e => e.WindowTitle == CaptureGapMetadata.Title &&
            e.Metadata.GetValueOrDefault(CaptureGapMetadata.Reason) == reason);
        Assert.Equal(SourceKind.SystemControl, gap.Source);
        Assert.Equal(PrivacyLevel.LocalOnly, gap.Privacy);
        Assert.Equal("AiAssistant", gap.AppName);
        Assert.Null(gap.ExtractedText);
        Assert.Null(gap.Summary);
        Assert.Null(gap.MediaRef);
        Assert.Equal(4, gap.Metadata.Count);
        Assert.Equal(count.ToString(System.Globalization.CultureInfo.InvariantCulture), gap.Metadata[CaptureGapMetadata.Count]);
        Assert.Equal(gap.Timestamp.OccurredAtUtc, DateTimeOffset.Parse(gap.Metadata[CaptureGapMetadata.FirstUtc],
            System.Globalization.CultureInfo.InvariantCulture));
        Assert.True(DateTimeOffset.Parse(gap.Metadata[CaptureGapMetadata.LastUtc],
            System.Globalization.CultureInfo.InvariantCulture) >= gap.Timestamp.OccurredAtUtc);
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
