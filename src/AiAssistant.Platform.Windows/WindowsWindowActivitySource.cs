using System.Runtime.CompilerServices;
using AiAssistant.Application.Policies;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;

namespace AiAssistant.Platform.Windows;

/// <summary>
/// Event-driven foreground window &amp; focus source. A change of foreground window is always
/// evidence; while the window stays the same the source samples the accessibility tree and only
/// asks for a frame when the text actually changed (or when the app exposes no accessible text,
/// in which case OCR needs the periodic frame). Idle input suppresses frames entirely.
/// Never captures keystrokes or clipboard contents.
/// </summary>
public sealed class WindowsWindowActivitySource(
    IClock clock,
    IScreenCapture? screenCapture = null,
    ITextExtractor? textExtractor = null,
    IInputIdleProbe? idleProbe = null,
    ScreenCaptureCadenceOptions? cadenceOptions = null) : IWindowActivitySource
{
    private readonly ScreenCaptureCadencePolicy _cadence = new(cadenceOptions);

    public SourceKind Kind => SourceKind.WindowActivity;

    public CapabilityState Capability => OperatingSystem.IsWindows()
        ? CapabilityState.Supported(CapabilityKind.WindowActivity, "Win32 前台窗口 + 进程信息")
        : CapabilityState.Unavailable(CapabilityKind.WindowActivity, "Windows 适配器仅在 Windows 主机可用");

    public Task<CapturedSample?> GetCurrentForegroundAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
        {
            return Task.FromResult<CapturedSample?>(null);
        }

        var hwnd = Win32Native.GetForegroundWindow();
        if (hwnd == 0 || Win32WindowIdentity.FromHandle(hwnd) is not { } identity)
        {
            return Task.FromResult<CapturedSample?>(null);
        }

        var sample = new CapturedSample(
            clock.Now(),
            SourceKind.WindowActivity,
            identity.AppName,
            identity.WindowTitle,
            NativeWindowHandle: hwnd);

        return Task.FromResult<CapturedSample?>(sample);
    }

    public async IAsyncEnumerable<CapturedSample> CaptureAsync(
        CaptureContext context,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            yield break;
        }

        var fallbackInterval = ResolveFallbackInterval(context);
        var options = _cadence.Options;

        string? lastSignature = null;
        string? lastAccessibilityText = null;
        var accessibilityAvailable = false;
        var lastEmitUtc = DateTimeOffset.MinValue;
        var lastAccessibilitySampleUtc = DateTimeOffset.MinValue;

        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(400));
        while (await timer.WaitForNextTickAsync(ct))
        {
            var current = await GetCurrentForegroundAsync(ct);
            if (current is null)
            {
                continue;
            }

            var signature = $"{current.AppName}\u001F{current.WindowTitle}";
            var nowUtc = clock.UtcNow;
            var windowChanged = !string.Equals(signature, lastSignature, StringComparison.Ordinal);

            var sample = await SampleAccessibilityAsync(
                current,
                windowChanged,
                nowUtc,
                lastAccessibilitySampleUtc,
                windowChanged ? null : lastAccessibilityText,
                ct);

            var textChanged = false;
            if (sample.Sampled)
            {
                lastAccessibilitySampleUtc = nowUtc;
                accessibilityAvailable = sample.Available;
                lastAccessibilityText = sample.Available ? sample.Text : null;
                textChanged = sample.Available && sample.Changed;
            }

            var sinceEmit = nowUtc - lastEmitUtc;
            var isFallbackDue = sinceEmit >= fallbackInterval;
            var isContentDue = options.Enabled && textChanged && sinceEmit >= options.MinCaptureInterval;
            if (!windowChanged && !isFallbackDue && !isContentDue)
            {
                continue;
            }

            lastSignature = signature;
            lastEmitUtc = nowUtc;

            var decision = _cadence.Evaluate(new ScreenCaptureObservation(
                windowChanged,
                accessibilityAvailable,
                textChanged,
                idleProbe?.GetIdleDuration(),
                nowUtc));

            if (decision.CaptureFrame && screenCapture is not null && screenCapture.Capability.IsOperational)
            {
                var frames = await screenCapture.CaptureDisplaysAsync(
                    new ScreenCaptureTarget(current.NativeWindowHandle),
                    ct);
                if (frames.Count > 0)
                {
                    _cadence.RecordCapture(nowUtc);

                    // One record per display: the monitor hosting the foreground window keeps the
                    // window context, the other monitors are stored as desktop snapshots.
                    foreach (var frame in frames)
                    {
                        var metadata = ScreenCaptureMetadata.WithTrigger(
                            ScreenCaptureMetadata.FromDisplay(frame),
                            decision.Trigger.ToMetadataValue());
                        if (frame.IsForegroundDisplay)
                        {
                            yield return current with
                            {
                                Timestamp = frame.Timestamp,
                                Source = SourceKind.ScreenFrame,
                                RawMediaBytes = frame.EncodedPngBytes,
                                MediaKind = ContentKind.ScreenshotPng,
                                PerceptualHash = frame.PerceptualHash,
                                Metadata = metadata,
                                VisibleWindows = frame.VisibleWindows,
                                // Accessibility text is already known, so the pipeline must not run OCR on this frame.
                                ExtractedText = accessibilityAvailable ? lastAccessibilityText : null
                            };
                        }
                        else
                        {
                            // The frame carries the top-level window that display is showing, so the
                            // privacy blacklist is evaluated against the secondary monitor's own
                            // content instead of a "Desktop" placeholder no pattern can match.
                            yield return new CapturedSample(
                                frame.Timestamp,
                                SourceKind.ScreenFrame,
                                frame.AppName ?? ScreenCaptureLabels.DesktopAppName,
                                frame.WindowTitle ?? ScreenCaptureLabels.DescribeDisplay(frame.Display),
                                RawMediaBytes: frame.EncodedPngBytes,
                                MediaKind: ContentKind.ScreenshotPng,
                                PerceptualHash: frame.PerceptualHash,
                                Metadata: metadata);
                        }
                    }

                    continue;
                }
            }

            // No frame this tick: keep the text evidence so the timeline still shows what was on screen.
            yield return current with
            {
                ExtractedText = accessibilityAvailable ? lastAccessibilityText : null,
                Metadata = ScreenCaptureMetadata.WithTrigger(current.Metadata, decision.Trigger.ToMetadataValue())
            };
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private TimeSpan ResolveFallbackInterval(CaptureContext context)
    {
        if (_cadence.Options.Enabled)
        {
            return _cadence.Options.FallbackInterval;
        }

        return context.FallbackInterval <= TimeSpan.Zero ? TimeSpan.FromSeconds(10) : context.FallbackInterval;
    }

    /// <summary>
    /// Samples the accessibility tree at most every <see cref="ScreenCaptureCadenceOptions.AccessibilityRefreshInterval"/>,
    /// or immediately after a window switch. OCR is never invoked here: the request carries no PNG.
    /// </summary>
    private async Task<AccessibilitySample> SampleAccessibilityAsync(
        CapturedSample current,
        bool windowChanged,
        DateTimeOffset nowUtc,
        DateTimeOffset lastSampleUtc,
        string? previousText,
        CancellationToken ct)
    {
        if (textExtractor is null)
        {
            return AccessibilitySample.NotSampled;
        }

        if (!windowChanged && nowUtc - lastSampleUtc < _cadence.Options.AccessibilityRefreshInterval)
        {
            return AccessibilitySample.NotSampled;
        }

        try
        {
            var result = await textExtractor.ExtractAsync(
                new TextExtractionRequest(current.NativeWindowHandle, current.AppName, current.WindowTitle),
                ct);
            if (result.Method == TextExtractionMethod.AccessibilityTree && !string.IsNullOrWhiteSpace(result.Text))
            {
                var changed = !string.Equals(result.Text, previousText, StringComparison.Ordinal);
                return new AccessibilitySample(true, result.Text, true, changed);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // A wedged accessibility call must degrade to OCR, not stop the capture stream.
            return new AccessibilitySample(true, null, false, false);
        }

        return new AccessibilitySample(true, null, false, false);
    }

    private readonly record struct AccessibilitySample(bool Sampled, string? Text, bool Available, bool Changed)
    {
        public static AccessibilitySample NotSampled => new(false, null, false, false);
    }
}
