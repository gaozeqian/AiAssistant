using AiAssistant.Application.Policies;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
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
        private readonly List<EventWithMediaWrite> _mediaWrites = [];
        private readonly Lock _sync = new();
        public TimeSpan SimulatedWriteDelay { get; set; } = TimeSpan.Zero;

        public IReadOnlyList<ActivityEvent> Snapshot()
        {
            lock (_sync)
            {
                return _events.ToArray();
            }
        }

        public IReadOnlyList<EventWithMediaWrite> MediaWritesSnapshot()
        {
            lock (_sync)
            {
                return _mediaWrites.ToArray();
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

        public async Task AppendWithMediaBatchAsync(IReadOnlyList<EventWithMediaWrite> items, CancellationToken ct)
        {
            lock (_sync)
            {
                _mediaWrites.AddRange(items);
            }

            await AppendBatchAsync(items.Select(i => i.Event).ToArray(), ct);
        }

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

    [Fact]
    public async Task ControlCommandsBeforeStart_CompleteInlineAndApplyState()
    {
        // First-run onboarding defers capture while the tray menu and settings stay reachable.
        // A pause/resume or blacklist save must never wait for an acknowledgement that cannot
        // arrive (no consumer loop is running yet), otherwise the calling UI command hangs.
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 20, 2, 0, 0, TimeSpan.Zero));
        await using var coordinator = new BoundedCaptureCoordinator(
            [],
            new FakeTextExtractor(),
            new InMemoryEventRepository(),
            new PrivacyBlacklistPolicy(),
            clock,
            new CapturePipelineOptions(),
            NullLogger<BoundedCaptureCoordinator>.Instance);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        await coordinator.PauseAsync("paused before capture started", timeout.Token);
        Assert.True(coordinator.IsPaused);

        await coordinator.SetBlacklistedPatternsAsync(["E2E-Before-Start"], timeout.Token);
        Assert.Contains("E2E-Before-Start", coordinator.BlacklistedPatterns);

        await coordinator.SetSessionPausedAppsAsync(["BeforeStartApp"], timeout.Token);
        Assert.Contains("BeforeStartApp", coordinator.SessionPausedApps);

        await coordinator.ResumeAsync(timeout.Token);
        Assert.False(coordinator.IsPaused);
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
    public async Task SessionPausedApps_DropOnlyThatApp_AndCanBeResumed()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 20, 3, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryEventRepository();
        await using var coordinator = new BoundedCaptureCoordinator(
            [],
            new FakeTextExtractor(),
            repo,
            new PrivacyBlacklistPolicy(),
            clock,
            new CapturePipelineOptions { BoundedQueueCapacity = 16 },
            NullLogger<BoundedCaptureCoordinator>.Instance);

        await coordinator.StartAsync(CancellationToken.None);
        await coordinator.SubmitSampleAsync(
            new CapturedSample(((IClock)clock).Now(), SourceKind.WindowActivity, "Slack", "Before pause"),
            CancellationToken.None);
        await WaitUntilAsync(() => repo.Snapshot().Any(e => e.WindowTitle == "Before pause"));

        await coordinator.SetSessionPausedAppsAsync(["Slack"], CancellationToken.None);
        Assert.Contains("Slack", coordinator.SessionPausedApps);

        clock.UtcNow = clock.UtcNow.AddSeconds(1);
        await coordinator.SubmitSampleAsync(
            new CapturedSample(((IClock)clock).Now(), SourceKind.WindowActivity, "Slack", "During session pause"),
            CancellationToken.None);
        // A composite frame attributed to another app still contains the paused window.
        await coordinator.SubmitSampleAsync(
            new CapturedSample(
                ((IClock)clock).Now(),
                SourceKind.ScreenFrame,
                "Chrome",
                "Composite frame",
                VisibleWindows: [new ScreenCaptureWindowRef("Slack", "Channel")]),
            CancellationToken.None);
        await coordinator.SubmitSampleAsync(
            new CapturedSample(((IClock)clock).Now(), SourceKind.WindowActivity, "Rider", "Not paused"),
            CancellationToken.None);
        await WaitUntilAsync(() => repo.Snapshot().Any(e => e.WindowTitle == "Not paused"));

        Assert.DoesNotContain(repo.Snapshot(), e => e.WindowTitle == "During session pause");
        Assert.DoesNotContain(repo.Snapshot(), e => e.WindowTitle == "Composite frame");
        Assert.True(coordinator.GetMetricsSnapshot().DroppedBySessionPause >= 2);

        await coordinator.SetSessionPausedAppsAsync([], CancellationToken.None);
        clock.UtcNow = clock.UtcNow.AddSeconds(1);
        await coordinator.SubmitSampleAsync(
            new CapturedSample(((IClock)clock).Now(), SourceKind.WindowActivity, "Slack", "After resume"),
            CancellationToken.None);
        await WaitUntilAsync(() => repo.Snapshot().Any(e => e.WindowTitle == "After resume"));
        Assert.Empty(coordinator.SessionPausedApps);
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

    [Fact]
    public async Task ManualSnapshot_SecondaryDisplayShowingBlacklistedApp_IsDropped()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 20, 4, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryEventRepository();
        var now = ((IClock)clock).Now();

        // Display 1 shows the editor; display 2 shows a password manager. Both frames reach the
        // pipeline, so the blacklist must be evaluated against each display's own window instead of
        // a shared "Desktop" placeholder that no pattern can match.
        var frames = new[]
        {
            new ScreenCaptureFrame(
                now,
                200,
                120,
                0x00FF_00FF_00FF_00FFUL,
                [1, 2, 3],
                new DisplayInfo("\\\\.\\DISPLAY1", "1", 0, 0, 1920, 1080, IsPrimary: true),
                IsForegroundDisplay: true),
            new ScreenCaptureFrame(
                now,
                200,
                120,
                0xFF00_FF00_FF00_FF00UL,
                [4, 5, 6],
                new DisplayInfo("\\\\.\\DISPLAY2", "2", 1920, 0, 1920, 1080, IsPrimary: false),
                IsForegroundDisplay: false,
                AppName: "1Password",
                WindowTitle: "Master Vault")
        };

        await using var coordinator = new BoundedCaptureCoordinator(
            [],
            new FakeTextExtractor(),
            repo,
            new PrivacyBlacklistPolicy(),
            clock,
            new CapturePipelineOptions { BoundedQueueCapacity = 4 },
            NullLogger<BoundedCaptureCoordinator>.Instance,
            screenCapture: new FakeScreenCapture(frames),
            windowActivitySource: new FakeWindowActivitySource(
                new CapturedSample(now, SourceKind.WindowActivity, "Code", "Main.cs")));

        await coordinator.StartAsync(CancellationToken.None);
        await coordinator.CaptureImmediateSnapshotAsync(CancellationToken.None);

        await WaitUntilAsync(() => repo.Snapshot().Any(e => e.WindowTitle == "Main.cs"));
        var events = repo.Snapshot();
        Assert.DoesNotContain(events, e => e.WindowTitle.Contains("Master Vault", StringComparison.Ordinal));
        Assert.DoesNotContain(events, e => string.Equals(e.AppName, "1Password", StringComparison.Ordinal));
        // The placeholder label must never be used when the display does report a window: that is
        // exactly the shape of the bypass the blacklist cannot see.
        Assert.DoesNotContain(
            events,
            e => string.Equals(e.AppName, ScreenCaptureLabels.DesktopAppName, StringComparison.Ordinal));
        Assert.True(coordinator.GetMetricsSnapshot().DroppedByBlacklist >= 1);
    }

    [Fact]
    public async Task ManualSnapshot_SecondaryDisplayWithoutResolvedWindow_KeepsNeutralDesktopLabel()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 20, 5, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryEventRepository();
        var now = ((IClock)clock).Now();

        // An idle monitor reports no window: the frame keeps the historical neutral label so the
        // timeline still shows a desktop snapshot instead of an empty app name.
        var frames = new[]
        {
            new ScreenCaptureFrame(
                now,
                200,
                120,
                0b1010_0000UL,
                [1, 2, 3],
                new DisplayInfo("\\\\.\\DISPLAY2", "2", 1920, 0, 1920, 1080, IsPrimary: false),
                IsForegroundDisplay: false)
        };

        await using var coordinator = new BoundedCaptureCoordinator(
            [],
            new FakeTextExtractor(),
            repo,
            new PrivacyBlacklistPolicy(),
            clock,
            new CapturePipelineOptions { BoundedQueueCapacity = 4 },
            NullLogger<BoundedCaptureCoordinator>.Instance,
            screenCapture: new FakeScreenCapture(frames),
            windowActivitySource: new FakeWindowActivitySource(
                new CapturedSample(now, SourceKind.WindowActivity, "Code", "Main.cs")));

        await coordinator.StartAsync(CancellationToken.None);
        await coordinator.CaptureImmediateSnapshotAsync(CancellationToken.None);

        await WaitUntilAsync(() => repo.Snapshot().Count > 0);
        var persisted = repo.Snapshot().First(e => e.Source == SourceKind.ScreenFrame);
        Assert.Equal(ScreenCaptureLabels.DesktopAppName, persisted.AppName);
        Assert.Equal("显示器 2", persisted.WindowTitle);
    }

    [Fact]
    public async Task CompositeFrame_WhoseVisibleWindowsIncludeABlacklistedApp_IsDropped()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 20, 6, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryEventRepository();
        await using var coordinator = new BoundedCaptureCoordinator(
            [],
            new FakeTextExtractor(),
            repo,
            new PrivacyBlacklistPolicy(),
            clock,
            new CapturePipelineOptions { BoundedQueueCapacity = 4 },
            NullLogger<BoundedCaptureCoordinator>.Instance);

        await coordinator.StartAsync(CancellationToken.None);

        // Wayland portal frame: the compositor picked the area, so the adapter lists every window it
        // contains. The frame's own app name is innocuous; the list is what must stop it.
        await coordinator.SubmitSampleAsync(
            new CapturedSample(
                ((IClock)clock).Now(),
                SourceKind.ScreenFrame,
                "Code",
                "Main.cs",
                RawMediaBytes: new byte[] { 1, 2, 3 },
                MediaKind: ContentKind.ScreenshotPng,
                PerceptualHash: 0x0F0F_0F0F_0F0F_0F0FUL,
                VisibleWindows:
                [
                    new ScreenCaptureWindowRef("Code", "Main.cs"),
                    new ScreenCaptureWindowRef("KeePassXC", "Passwords")
                ]),
            CancellationToken.None);

        clock.UtcNow = clock.UtcNow.AddSeconds(3);
        // Same foreground app with an innocuous window set is stored: only the contents decide.
        await coordinator.SubmitSampleAsync(
            new CapturedSample(
                ((IClock)clock).Now(),
                SourceKind.ScreenFrame,
                "Code",
                "Main.cs",
                RawMediaBytes: new byte[] { 4, 5, 6 },
                MediaKind: ContentKind.ScreenshotPng,
                PerceptualHash: 0xF0F0_F0F0_F0F0_F0F0UL,
                VisibleWindows: [new ScreenCaptureWindowRef("Code", "Main.cs")]),
            CancellationToken.None);

        await WaitUntilAsync(() => repo.Snapshot().Count > 0);
        var persisted = Assert.Single(repo.Snapshot());
        Assert.Equal("Main.cs", persisted.WindowTitle);
        Assert.True(coordinator.GetMetricsSnapshot().DroppedByBlacklist >= 1);
    }

    [Fact]
    public async Task SuppressingEnrichment_WithholdsMediaButPersistsTheEvent()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 11, 1, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryEventRepository();
        var policy = new PrivacyBlacklistPolicy();
        await using var coordinator = new BoundedCaptureCoordinator(
            [],
            new FakeTextExtractor(),
            repo,
            policy,
            clock,
            new CapturePipelineOptions(),
            NullLogger<BoundedCaptureCoordinator>.Instance,
            enrichmentPipeline: new SuppressingEnrichmentPipeline());

        await coordinator.StartAsync(CancellationToken.None);
        await coordinator.SubmitSampleAsync(
            new CapturedSample(
                ((IClock)clock).Now(),
                SourceKind.ScreenFrame,
                "Code",
                "Main.cs",
                RawMediaBytes: [1, 2, 3],
                MediaKind: ContentKind.ScreenshotPng,
                PerceptualHash: 0x0F0F_0F0F_0F0F_0F0FUL),
            CancellationToken.None);

        await WaitUntilAsync(() => repo.Snapshot().Count == 1);
        var write = Assert.Single(repo.MediaWritesSnapshot());
        Assert.Null(write.RawMediaBytes);
        Assert.Equal("1", write.Event.Metadata[SensitiveMediaMetadata.MediaSuppressed]);
    }

    private sealed class ThrowingEnrichmentPipeline : IEventEnrichmentPipeline
    {
        public Task<ActivityEvent> EnrichAsync(EventProcessingRequest request, CancellationToken ct) =>
            throw new InvalidOperationException("preprocessing unavailable");
    }

    private sealed class SuppressingEnrichmentPipeline : IEventEnrichmentPipeline
    {
        public Task<ActivityEvent> EnrichAsync(EventProcessingRequest request, CancellationToken ct) =>
            Task.FromResult(request.Event);

        public Task<EventEnrichmentResult> EnrichWithMediaAsync(
            EventProcessingRequest request,
            CancellationToken ct)
        {
            var metadata = new Dictionary<string, string>(request.Event.Metadata)
            {
                [SensitiveMediaMetadata.MediaSuppressed] = "1"
            };
            return Task.FromResult(new EventEnrichmentResult(
                request.Event with { Metadata = metadata },
                ScreenshotPng: null,
                MediaSuppressed: true));
        }
    }

    private sealed class FakeScreenCapture(params ScreenCaptureFrame[] frames) : IScreenCapture
    {
        public CapabilityState Capability => CapabilityState.Supported(CapabilityKind.ScreenCapture, "FakeCapture");

        public Task<IReadOnlyList<ScreenCaptureFrame>> CaptureDisplaysAsync(
            ScreenCaptureTarget target,
            CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ScreenCaptureFrame>>(frames);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeWindowActivitySource(CapturedSample? sample) : IWindowActivitySource
    {
        public SourceKind Kind => SourceKind.WindowActivity;

        public CapabilityState Capability => CapabilityState.Supported(CapabilityKind.WindowActivity, "FakeWindow");

        public Task<CapturedSample?> GetCurrentForegroundAsync(CancellationToken ct) => Task.FromResult(sample);

        public IAsyncEnumerable<CapturedSample> CaptureAsync(CaptureContext context, CancellationToken ct) =>
            Empty();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static async IAsyncEnumerable<CapturedSample> Empty()
        {
            await Task.CompletedTask;
            yield break;
        }
    }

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
