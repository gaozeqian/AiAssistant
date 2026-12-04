using System.Runtime.CompilerServices;
using AiAssistant.Application.Imaging;
using AiAssistant.Application.Policies;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using AiAssistant.Platform.Linux.Accessibility;
using AiAssistant.Platform.Linux.Desktop;
using AiAssistant.Platform.Linux.PipeWire;
using AiAssistant.Platform.Linux.Portal;
using AiAssistant.Platform.Linux.X11;
using Microsoft.Extensions.Logging;

namespace AiAssistant.Platform.Linux;

public sealed class WaylandPipeWireOptions
{
    /// <summary>Continuous PipeWire streaming is the default on Wayland; screenshots stay the fallback.</summary>
    public bool EnablePipeWire { get; init; } = true;

    /// <summary>How long a capture waits for the next PipeWire frame before falling back.</summary>
    public TimeSpan FrameTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Reuse a cached frame when it is at most this old.</summary>
    public TimeSpan MaxFrameAge { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Minimum spacing between copied frames; protects CPU and memory at monitor refresh rates.</summary>
    public TimeSpan MinFrameInterval { get; init; } = TimeSpan.FromSeconds(1);
}

public sealed class WaylandScreenCapture(
    IXdgPortalClient portalClient,
    XdgPortalSessionManager sessionManager,
    IClock clock,
    ILogger<WaylandScreenCapture> logger,
    PipeWireScreenCastStream? pipeWireStream = null,
    WaylandPipeWireOptions? pipeWireOptions = null,
    IAtSpiAccessibilityClient? atSpi = null) : IScreenCapture
{
    private readonly SemaphoreSlim _streamGate = new(1, 1);
    private bool _streamStarted;

    /// <summary>
    /// Windows that may be inside the portal capture. Wayland forbids the global window enumeration
    /// X11 offers, so AT-SPI is the only signal; the host's privacy blacklist then drops the frame when
    /// any of them matches. Null when accessibility is unavailable, in which case only the foreground
    /// window is checked (pre-existing behaviour).
    /// </summary>
    private async Task<IReadOnlyList<ScreenCaptureWindowRef>?> VisibleWindowsAsync(AtSpiRect? area, CancellationToken ct)
    {
        if (atSpi is null)
        {
            return null;
        }

        IReadOnlyList<AtSpiWindowSnapshot> windows;
        try
        {
            windows = await atSpi.GetVisibleWindowsAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(
                "AT-SPI window enumeration before a portal capture failed with {ExceptionType}.",
                ex.GetType().Name);
            return null;
        }

        if (windows.Count == 0)
        {
            return null;
        }

        var result = new List<ScreenCaptureWindowRef>(windows.Count);
        foreach (var window in windows)
        {
            // Windows without extents are kept: an unknown rectangle must be assumed to overlap,
            // otherwise a toolkit that omits Component.GetExtents would silently bypass the blacklist.
            if (area is not null && window.Extents is { } extents && !area.Intersects(extents))
            {
                continue;
            }

            result.Add(new ScreenCaptureWindowRef(window.AppName, window.Title));
        }

        return result.Count == 0 ? null : result;
    }

    /// <summary>Captured area of the selected portal source, when the portal reports it.</summary>
    private static AtSpiRect? CaptureArea(PortalStreamDescriptor? stream)
    {
        if (stream is null ||
            stream.Width <= 0 ||
            stream.Height <= 0 ||
            stream.PositionX is not { } x ||
            stream.PositionY is not { } y)
        {
            return null;
        }

        return new AtSpiRect(x, y, stream.Width, stream.Height);
    }

    /// <summary>Display identity for monitor sources; window/virtual sources have no single output.</summary>
    private static DisplayInfo? MonitorDisplay(PortalStreamDescriptor? stream)
    {
        if (stream is null ||
            !stream.IsMonitorSource ||
            stream.Width <= 0 ||
            stream.Height <= 0 ||
            stream.PositionX is not { } x ||
            stream.PositionY is not { } y)
        {
            return null;
        }

        var id = string.IsNullOrWhiteSpace(stream.StreamId) ? $"portal-{stream.NodeId}" : stream.StreamId!;
        return new DisplayInfo(id, id, x, y, stream.Width, stream.Height, IsPrimary: false);
    }

    public CapabilityState Capability
    {
        get
        {
            if (pipeWireStream is not null &&
                (pipeWireOptions?.EnablePipeWire ?? true) &&
                pipeWireStream.Capability.IsOperational)
            {
                return pipeWireStream.Capability;
            }

            return sessionManager.Snapshot.Status switch
            {
                XdgPortalSessionStatus.Unavailable => CapabilityState.Unavailable(CapabilityKind.ScreenCapture, sessionManager.Snapshot.Summary),
                XdgPortalSessionStatus.Degraded => CapabilityState.Degraded(CapabilityKind.ScreenCapture, sessionManager.Snapshot.Summary, "请检查 xdg-desktop-portal 及其桌面后端。"),
                _ => CapabilityState.Degraded(
                    CapabilityKind.ScreenCapture,
                    $"Wayland portal on-demand capture; {sessionManager.Snapshot.Summary}",
                    "Authorize the xdg-desktop-portal screen dialog. Screenshots remain available when the PipeWire stream cannot start. "
                    + "Wayland 不提供全局窗口列表，隐私黑名单只能覆盖暴露 AT-SPI 无障碍的应用。")
            };
        }
    }

    public async Task<IReadOnlyList<ScreenCaptureFrame>> CaptureDisplaysAsync(ScreenCaptureTarget target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var session = await sessionManager.EnsureSessionAsync(ct);
            if (session is null)
            {
                return [];
            }

            var stream = session.Streams.Count > 0 ? session.Streams[0] : null;
            var area = CaptureArea(stream);
            var display = MonitorDisplay(stream);
            var visibleWindows = await VisibleWindowsAsync(area, ct);

            if (pipeWireStream is not null && (pipeWireOptions?.EnablePipeWire ?? true))
            {
                await EnsurePipeWireStartedAsync(session, ct);
                var frame = await pipeWireStream.CaptureAsync(
                    pipeWireOptions?.MaxFrameAge ?? TimeSpan.FromSeconds(2),
                    pipeWireOptions?.FrameTimeout ?? TimeSpan.FromSeconds(5),
                    ct);
                if (frame is not null)
                {
                    var frameHash = PerceptualHash.ComputeFromBgra32(
                        frame.Bgra32,
                        frame.Width,
                        frame.Height,
                        frame.Width * 4);
                    var framePng = PngCodec.EncodeBgra32(frame.Bgra32, frame.Width, frame.Height);
                    // The portal stream is chosen by the compositor; it may cover one or all displays.
                    return
                    [
                        new ScreenCaptureFrame(
                            clock.Now(),
                            frame.Width,
                            frame.Height,
                            frameHash,
                            framePng,
                            display,
                            IsForegroundDisplay: true,
                            VisibleWindows: visibleWindows)
                    ];
                }
            }

            // Fallback: portal Screenshot returns a bounded PNG when the continuous stream is unavailable.
            var png = await portalClient.CaptureScreenshotAsync(ct);
            if (!PngCodec.TryDecodeToBgra32(png, out var bgra, out var width, out var height, out var hash) || bgra is null)
            {
                return [];
            }

            return
            [
                new ScreenCaptureFrame(
                    clock.Now(),
                    width,
                    height,
                    hash,
                    png,
                    display,
                    IsForegroundDisplay: true,
                    VisibleWindows: visibleWindows)
            ];
        }
        catch (XdgPortalRequestException)
        {
            await ResetStreamAsync();
            await sessionManager.InvalidateAsync(clearRestoreToken: true, ct);
            return [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Wayland portal capture skipped after {ExceptionType}.", ex.GetType().Name);
            return [];
        }
    }

    public ValueTask DisposeAsync()
    {
        pipeWireStream?.Stop();
        _streamGate.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task EnsurePipeWireStartedAsync(PortalScreenCastSession session, CancellationToken ct)
    {
        if (_streamStarted)
        {
            return;
        }

        await _streamGate.WaitAsync(ct);
        try
        {
            if (_streamStarted)
            {
                return;
            }

            var descriptor = session.Streams[0];
            using var remote = await portalClient.OpenPipeWireRemoteAsync(session.SessionPath, ct);
            var serial = descriptor.PipeWireSerial is > 0 ? (uint)descriptor.PipeWireSerial.Value : (uint?)null;
            if (pipeWireStream!.TryStart(
                    remote,
                    serial,
                    descriptor.NodeId,
                    Math.Max(descriptor.Width, 1),
                    Math.Max(descriptor.Height, 1),
                    out var error))
            {
                _streamStarted = true;
            }
            else
            {
                logger.LogInformation("PipeWire stream unavailable; using portal screenshots ({Reason}).", error);
            }
        }
        finally
        {
            _streamGate.Release();
        }
    }

    private async Task ResetStreamAsync()
    {
        pipeWireStream?.Stop();
        await _streamGate.WaitAsync();
        try
        {
            _streamStarted = false;
        }
        finally
        {
            _streamGate.Release();
        }
    }
}

/// <summary>Dynamic screen adapter that follows Wayland to X11 runtime fallback without restarting the capture pipeline.</summary>
public sealed class LinuxScreenCapture : IScreenCapture
{
    private readonly LinuxDisplayBackendState _backend;
    private readonly WaylandScreenCapture _wayland;
    private readonly X11ScreenCapture _x11;

    public LinuxScreenCapture(
        LinuxDisplayBackendState backend,
        WaylandScreenCapture wayland,
        X11ScreenCapture x11)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(wayland);
        ArgumentNullException.ThrowIfNull(x11);
        _backend = backend;
        _wayland = wayland;
        _x11 = x11;
    }

    public CapabilityState Capability => !OperatingSystem.IsLinux()
        ? CapabilityState.Unavailable(CapabilityKind.ScreenCapture, "Linux 采集在当前主机不可用")
        : _backend.Decision.Backend == LinuxDisplayBackendKind.Wayland ? _wayland.Capability : _x11.Capability;

    public Task<IReadOnlyList<ScreenCaptureFrame>> CaptureDisplaysAsync(ScreenCaptureTarget target, CancellationToken ct) =>
        _backend.Decision.Backend == LinuxDisplayBackendKind.Wayland
            ? _wayland.CaptureDisplaysAsync(target, ct)
            : _x11.CaptureDisplaysAsync(target, ct);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class LinuxWindowActivitySource(
    LinuxDisplayBackendState backend,
    IAtSpiAccessibilityClient atSpi,
    IClock clock,
    X11ScreenCapture x11ScreenCapture,
    ITextExtractor? textExtractor = null,
    IInputIdleProbe? idleProbe = null,
    ScreenCaptureCadenceOptions? cadenceOptions = null) : IWindowActivitySource
{
    private readonly AtSpiWindowActivitySource _waylandSource = new(atSpi, clock);
    private readonly X11WindowActivitySource _x11Source = new(clock);
    private readonly ScreenCaptureCadencePolicy _cadence = new(cadenceOptions);

    public SourceKind Kind => SourceKind.WindowActivity;

    public CapabilityState Capability => !OperatingSystem.IsLinux()
        ? CapabilityState.Unavailable(CapabilityKind.WindowActivity, "Linux 窗口采集在当前主机不可用")
        : backend.Decision.Backend == LinuxDisplayBackendKind.Wayland ? _waylandSource.Capability : _x11Source.Capability;

    public Task<CapturedSample?> GetCurrentForegroundAsync(CancellationToken ct) =>
        backend.Decision.Backend == LinuxDisplayBackendKind.Wayland
            ? _waylandSource.GetCurrentForegroundAsync(ct)
            : _x11Source.GetCurrentForegroundAsync(ct);

    public async IAsyncEnumerable<CapturedSample> CaptureAsync(CaptureContext context, [EnumeratorCancellation] CancellationToken ct)
    {
        var options = _cadence.Options;
        var fallbackInterval = options.Enabled
            ? options.FallbackInterval
            : context.FallbackInterval <= TimeSpan.Zero ? TimeSpan.FromSeconds(10) : context.FallbackInterval;

        string? lastSignature = null;
        string? lastAccessibilityText = null;
        var accessibilityAvailable = false;
        var lastEmit = DateTimeOffset.MinValue;
        var lastAccessibilitySampleUtc = DateTimeOffset.MinValue;

        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(450));
        while (await timer.WaitForNextTickAsync(ct))
        {
            var isWayland = backend.Decision.Backend == LinuxDisplayBackendKind.Wayland;
            var current = isWayland
                ? await _waylandSource.GetCurrentForegroundAsync(ct)
                : await _x11Source.GetCurrentForegroundAsync(ct);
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

            var sinceEmit = nowUtc - lastEmit;
            var isFallbackDue = sinceEmit >= fallbackInterval;
            var isContentDue = options.Enabled && textChanged && sinceEmit >= options.MinCaptureInterval;
            if (!windowChanged && !isFallbackDue && !isContentDue)
            {
                continue;
            }

            lastSignature = signature;
            lastEmit = nowUtc;

            var decision = _cadence.Evaluate(new ScreenCaptureObservation(
                windowChanged,
                accessibilityAvailable,
                textChanged,
                idleProbe?.GetIdleDuration(),
                nowUtc));

            // Only X11 attaches continuous screen frames; Wayland portal capture is user-triggered to avoid recurring prompts.
            if (decision.CaptureFrame && !isWayland && x11ScreenCapture.Capability.IsOperational)
            {
                var frames = await x11ScreenCapture.CaptureDisplaysAsync(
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
                                // Wayland portal streams cover an area the compositor picked, so the
                                // adapter lists every window inside it; null for X11 (exact identity).
                                VisibleWindows = frame.VisibleWindows,
                                ExtractedText = accessibilityAvailable ? lastAccessibilityText : null
                            };
                        }
                        else
                        {
                            // X11 reports the window each monitor shows so the privacy blacklist sees a
                            // secondary monitor's own content. A portal frame stays foreground-attributed
                            // because the compositor picks the stream and exposes no per-monitor windows.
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
            // AT-SPI/D-Bus can time out mid-call; degrade to OCR cadence instead of ending the stream.
            return new AccessibilitySample(true, null, false, false);
        }

        return new AccessibilitySample(true, null, false, false);
    }

    private readonly record struct AccessibilitySample(bool Sampled, string? Text, bool Available, bool Changed)
    {
        public static AccessibilitySample NotSampled => new(false, null, false, false);
    }
}

public sealed class LinuxTextExtractor(
    IAtSpiAccessibilityClient atSpi,
    IImageOcrRecognizer? ocr = null) : ITextExtractor
{
    public CapabilityState AccessibilityCapability => atSpi.Capability;

    public CapabilityState OcrCapability => ocr is not null
        ? ocr.Capability
        : CapabilityState.Degraded(
            CapabilityKind.Ocr,
            "未配置图像 OCR 兜底（无障碍文本可用）",
            "请安装 OCR 模型资产后点击「重新检查」。");

    public async Task<ExtractedTextResult> ExtractAsync(TextExtractionRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var text = await atSpi.ExtractTextAsync(request.WindowHandle, ct);
        if (!string.IsNullOrWhiteSpace(text))
        {
            return new ExtractedTextResult(text, TextExtractionMethod.AccessibilityTree, 0.90);
        }

        if (ocr is not null &&
            request.ScreenshotPngBytes is { Length: > 0 } png &&
            PngCodec.TryDecodeToBgra32(png, out var bgra, out var width, out var height, out _) &&
            bgra is not null)
        {
            var ocrText = await ocr.RecognizeAsync(new ImageFrameBuffer(bgra, width, height), ct);
            if (!string.IsNullOrWhiteSpace(ocrText))
            {
                return new ExtractedTextResult(ocrText.Trim(), TextExtractionMethod.SystemOcr, 0.75);
            }
        }

        var fallback = string.IsNullOrWhiteSpace(request.WindowTitle)
            ? request.AppName
            : $"{request.AppName} - {request.WindowTitle}";
        return new ExtractedTextResult(fallback, TextExtractionMethod.None, 0.50);
    }
}
