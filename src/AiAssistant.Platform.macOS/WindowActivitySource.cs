using System.Runtime.CompilerServices;
using AiAssistant.Application.Policies;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using AiAssistant.Platform.macOS.Ipc;

namespace AiAssistant.Platform.macOS;

/// <summary>
/// macOS NSWorkspace + AXUIElement foreground window adapter over Swift Helper IPC.
/// Resilient across helper restarts: transient IPC disconnects skip ticks without terminating the capture stream.
/// Frames follow the shared cadence policy, so an AX-readable window is captured on window switches and
/// content changes rather than on every heartbeat.
/// </summary>
public sealed class WindowActivitySource(
    IMacHelperSupervisor supervisor,
    IClock clock,
    IScreenCapture? screenCapture = null,
    ITextExtractor? textExtractor = null,
    IInputIdleProbe? idleProbe = null,
    ScreenCaptureCadenceOptions? cadenceOptions = null,
    TimeSpan? pollInterval = null) : IWindowActivitySource
{
    private readonly TimeSpan _pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(400);
    private readonly ScreenCaptureCadencePolicy _cadence = new(cadenceOptions);

    public SourceKind Kind => SourceKind.WindowActivity;

    public CapabilityState Capability => MacHelperCapabilityEvaluator.EvaluateHelperCapability(
        supervisor,
        CapabilityKind.WindowActivity,
        supervisor.Permissions.Accessibility,
        "NSWorkspace + AXUIElement 前台窗口识别",
        "请在「系统设置 > 隐私与安全性 > 辅助功能」中启用 AiAssistant 以获取完整窗口标题。",
        degradeInsteadOfRequirePermission: true);

    public async Task<CapturedSample?> GetCurrentForegroundAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var response = await supervisor.InvokeAsync(
            new MacIpcRequest(string.Empty, MacHelperProtocol.Methods.ForegroundWindow),
            ct);

        if (!response.Ok || response.Window is null || string.IsNullOrWhiteSpace(response.Window.AppName))
        {
            return null;
        }

        var meta = string.IsNullOrWhiteSpace(response.Window.BundleId)
            ? null
            : new Dictionary<string, string>(StringComparer.Ordinal) { ["bundleId"] = response.Window.BundleId! };

        var title = string.IsNullOrWhiteSpace(response.Window.WindowTitle)
            ? response.Window.AppName
            : response.Window.WindowTitle;

        return new CapturedSample(
            clock.Now(),
            SourceKind.WindowActivity,
            response.Window.AppName,
            title,
            NativeWindowHandle: (nint)response.Window.WindowId,
            Metadata: meta);
    }

    public async IAsyncEnumerable<CapturedSample> CaptureAsync(
        CaptureContext context,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var fallbackInterval = ResolveFallbackInterval(context);
        var options = _cadence.Options;

        string? lastSignature = null;
        string? lastAccessibilityText = null;
        var accessibilityAvailable = false;
        var lastEmitUtc = DateTimeOffset.MinValue;
        var lastAccessibilitySampleUtc = DateTimeOffset.MinValue;

        using var timer = new PeriodicTimer(_pollInterval);
        while (await timer.WaitForNextTickAsync(ct))
        {
            if (supervisor.Status is MacHelperSupervisorStatus.Unavailable or MacHelperSupervisorStatus.ProtocolIncompatible)
            {
                yield break;
            }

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
                                ExtractedText = accessibilityAvailable ? lastAccessibilityText : null
                            };
                        }
                        else
                        {
                            // The helper reports the window each display shows, so the privacy blacklist
                            // is evaluated against the secondary monitor's own content instead of the
                            // frontmost app or a "Desktop" placeholder.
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
            // Helper IPC can drop mid-call; fall back to OCR cadence instead of ending the stream.
            return new AccessibilitySample(true, null, false, false);
        }

        return new AccessibilitySample(true, null, false, false);
    }

    private readonly record struct AccessibilitySample(bool Sampled, string? Text, bool Available, bool Changed)
    {
        public static AccessibilitySample NotSampled => new(false, null, false, false);
    }
}
