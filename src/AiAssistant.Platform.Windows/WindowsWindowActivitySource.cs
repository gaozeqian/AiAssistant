using System.Runtime.CompilerServices;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;

namespace AiAssistant.Platform.Windows;

/// <summary>
/// Event-driven foreground window &amp; focus source with 10s periodic fallback heartbeat (design.md §3.2, §9).
/// Never captures keystrokes or clipboard contents.
/// </summary>
public sealed class WindowsWindowActivitySource(IClock clock, IScreenCapture? screenCapture = null) : IWindowActivitySource
{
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

        var fallbackInterval = context.FallbackInterval <= TimeSpan.Zero
            ? TimeSpan.FromSeconds(10)
            : context.FallbackInterval;

        string? lastSignature = null;
        var lastEmitUtc = DateTimeOffset.MinValue;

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
            var isChanged = !string.Equals(signature, lastSignature, StringComparison.Ordinal);
            var isFallbackDue = (nowUtc - lastEmitUtc) >= fallbackInterval;

            if (!isChanged && !isFallbackDue)
            {
                continue;
            }

            lastSignature = signature;
            lastEmitUtc = nowUtc;

            if (screenCapture is not null && screenCapture.Capability.IsOperational)
            {
                var frames = await screenCapture.CaptureDisplaysAsync(
                    new ScreenCaptureTarget(current.NativeWindowHandle),
                    ct);
                if (frames.Count > 0)
                {
                    // One record per display: the monitor hosting the foreground window keeps the
                    // window context, the other monitors are stored as desktop snapshots.
                    foreach (var frame in frames)
                    {
                        var metadata = ScreenCaptureMetadata.FromDisplay(frame);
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
                                VisibleWindows = frame.VisibleWindows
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

            yield return current;
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
