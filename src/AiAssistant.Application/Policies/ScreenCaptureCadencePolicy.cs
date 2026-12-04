namespace AiAssistant.Application.Policies;

/// <summary>
/// Tunables for event-driven capture (P1-4). The defaults keep a readable accessibility tree as the
/// primary evidence source: a window whose text is fresh is captured at most every
/// <see cref="MaxCaptureInterval"/> instead of on every heartbeat, while a canvas-only window that
/// yields no accessible text keeps the previous periodic cadence because OCR is the only reader.
/// </summary>
public sealed class ScreenCaptureCadenceOptions
{
    /// <summary>Shared immutable defaults; a policy instance keeps its own mutable state.</summary>
    public static ScreenCaptureCadenceOptions Default { get; } = new();

    /// <summary>Master switch. When false every emitted window event still carries a frame (legacy cadence).</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Heartbeat used when the accessibility tree yields no text, so OCR can still run.</summary>
    public TimeSpan FallbackInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How often the accessibility text is re-sampled to detect a content change.</summary>
    public TimeSpan AccessibilityRefreshInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Lower bound between two content-driven captures; debounces rapid edits and scrolling.</summary>
    public TimeSpan MinCaptureInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Upper bound: even a perfectly stable, accessibility-readable window gets a frame this often.</summary>
    public TimeSpan MaxCaptureInterval { get; init; } = TimeSpan.FromSeconds(90);

    /// <summary>While the user has touched neither keyboard nor mouse for this long, frames are skipped.</summary>
    public TimeSpan IdleSuppressionThreshold { get; init; } = TimeSpan.FromSeconds(90);
}

/// <summary>One polling observation handed to <see cref="ScreenCaptureCadencePolicy"/>.</summary>
public sealed record ScreenCaptureObservation(
    bool WindowChanged,
    bool AccessibilityAvailable,
    bool AccessibilityTextChanged,
    TimeSpan? InputIdle,
    DateTimeOffset NowUtc);

/// <summary>Why the cadence policy decided to capture or to skip a frame.</summary>
public enum ScreenCaptureTrigger
{
    /// <summary>Legacy behaviour: cadence disabled, every emitted window event carries a frame.</summary>
    Always = 0,
    WindowSwitch = 1,
    ContentChanged = 2,
    PeriodicFallback = 3,
    MaxInterval = 4,
    Suppressed = 5
}

public sealed record ScreenCaptureDecision(bool CaptureFrame, ScreenCaptureTrigger Trigger, string Reason);

public static class ScreenCaptureTriggerExtensions
{
    /// <summary>Stable kebab-case value stored in <c>capture.trigger</c>; never localise it.</summary>
    public static string ToMetadataValue(this ScreenCaptureTrigger trigger) => trigger switch
    {
        ScreenCaptureTrigger.Always => "always",
        ScreenCaptureTrigger.WindowSwitch => "window-switch",
        ScreenCaptureTrigger.ContentChanged => "content-changed",
        ScreenCaptureTrigger.PeriodicFallback => "periodic-fallback",
        ScreenCaptureTrigger.MaxInterval => "max-interval",
        _ => "accessibility-fresh"
    };
}

/// <summary>
/// Decides whether a screen frame is worth capturing right now. The rules are ordered so the most
/// specific signal wins: idle beats everything, a window switch is always evidence, an application
/// without accessible text falls back to a periodic frame for OCR, a content change refreshes the
/// frame, and a stable accessible window only gets a frame at the maximum interval.
/// </summary>
public sealed class ScreenCaptureCadencePolicy(ScreenCaptureCadenceOptions? options = null)
{
    private readonly ScreenCaptureCadenceOptions _options = options ?? ScreenCaptureCadenceOptions.Default;
    private DateTimeOffset? _lastCaptureUtc;

    public ScreenCaptureCadenceOptions Options => _options;

    public ScreenCaptureDecision Evaluate(ScreenCaptureObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);

        if (!_options.Enabled)
        {
            return new ScreenCaptureDecision(true, ScreenCaptureTrigger.Always, "cadence-disabled");
        }

        if (observation.InputIdle is { } idle && idle >= _options.IdleSuppressionThreshold)
        {
            return Suppressed("input-idle");
        }

        if (observation.WindowChanged)
        {
            return Capture(ScreenCaptureTrigger.WindowSwitch, "window-switch");
        }

        var sinceCapture = ElapsedSinceCapture(observation.NowUtc);

        // No accessible text means the only way to read the screen is OCR, so keep the periodic frame.
        if (!observation.AccessibilityAvailable)
        {
            return sinceCapture >= _options.FallbackInterval
                ? Capture(ScreenCaptureTrigger.PeriodicFallback, "no-accessibility")
                : Suppressed("no-accessibility-wait");
        }

        if (observation.AccessibilityTextChanged && sinceCapture >= _options.MinCaptureInterval)
        {
            return Capture(ScreenCaptureTrigger.ContentChanged, "content-changed");
        }

        if (sinceCapture >= _options.MaxCaptureInterval)
        {
            return Capture(ScreenCaptureTrigger.MaxInterval, "max-interval");
        }

        return Suppressed("accessibility-fresh");
    }

    /// <summary>Called only when a frame was actually produced, so a failed capture never resets the clock.</summary>
    public void RecordCapture(DateTimeOffset nowUtc) => _lastCaptureUtc = nowUtc;

    public void Reset() => _lastCaptureUtc = null;

    private TimeSpan ElapsedSinceCapture(DateTimeOffset nowUtc) =>
        _lastCaptureUtc is { } last ? nowUtc - last : TimeSpan.MaxValue;

    private static ScreenCaptureDecision Capture(ScreenCaptureTrigger trigger, string reason) => new(true, trigger, reason);

    private static ScreenCaptureDecision Suppressed(string reason) => new(false, ScreenCaptureTrigger.Suppressed, reason);
}
