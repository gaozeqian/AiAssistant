using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;

namespace AiAssistant.Application.Ports;

/// <summary>
/// Frame-size policy shared by every platform adapter so Windows, macOS and Linux downsample to the
/// same budget. 1280 (the original cap) discarded half of a 2560px display before the timeline ever
/// saw it, which is what made media previews unreadable; 1920 keeps 12px UI text recognizable.
/// </summary>
public static class ScreenCaptureLimits
{
    public const int MaxFrameWidth = 1920;
}

/// <summary>Identity and virtual-screen bounds of one display.</summary>
public sealed record DisplayInfo(
    string Id,
    string Name,
    int Left,
    int Top,
    int Width,
    int Height,
    bool IsPrimary);

/// <summary>
/// One captured display frame. A multi-monitor desktop yields one frame per display so each
/// monitor gets its own activity record instead of only the primary screen being stored.
/// <para>
/// <see cref="AppName"/> and <see cref="WindowTitle"/> identify the top-level window occupying that
/// display. Adapters that can resolve it must fill them in: the privacy blacklist matches on those
/// two fields, so a display labelled "Desktop" would be captured even when it shows a blacklisted
/// app (password manager, private browsing) on the second monitor. They stay null for the display
/// hosting the foreground window (the caller already has that identity) and for displays showing
/// nothing but shell surfaces.
/// </para>
/// </summary>
public sealed record ScreenCaptureFrame(
    OccurredTimestamp Timestamp,
    int Width,
    int Height,
    ulong PerceptualHash,
    byte[] EncodedPngBytes,
    DisplayInfo? Display = null,
    bool IsForegroundDisplay = false,
    string? AppName = null,
    string? WindowTitle = null,
    /// <summary>
    /// Windows whose pixels are inside this frame when no single window owns it (a portal stream may
    /// cover several outputs). The pipeline's blacklist rejects the frame when any of them matches.
    /// </summary>
    IReadOnlyList<ScreenCaptureWindowRef>? VisibleWindows = null);

/// <summary>What to capture: the foreground window handle lets the adapter pick its display.</summary>
public sealed record ScreenCaptureTarget(nint WindowHandle = 0);

/// <summary>
/// One window whose pixels are inside a captured image. Used when the adapter cannot name a single
/// owning window (a portal stream may cover several outputs), so the privacy blacklist can inspect
/// every app the frame exposes instead of only the frontmost one.
/// </summary>
public sealed record ScreenCaptureWindowRef(string AppName, string WindowTitle);

/// <summary>
/// Fallback labels for a display whose top-level window could not be resolved (an idle monitor, or an
/// adapter that cannot map monitors to windows). Centralised so every capture path labels the same way.
/// </summary>
public static class ScreenCaptureLabels
{
    public const string DesktopAppName = "Desktop";

    /// <summary>「显示器 2」when the display is known, plain「显示器」otherwise.</summary>
    public static string DescribeDisplay(DisplayInfo? display) =>
        display is null
            ? "显示器"
            : string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"显示器 {display.Name}");
}

/// <summary>Stable event metadata keys describing which display a frame came from.</summary>
public static class ScreenCaptureMetadata
{
    public const string DisplayId = "display.id";
    public const string DisplayName = "display.name";
    public const string DisplayBounds = "display.bounds";
    public const string DisplayPrimary = "display.primary";
    public const string DisplayForeground = "display.foreground";

    /// <summary>
    /// Why this record exists: <c>window-switch</c>, <c>content-changed</c>, <c>periodic-fallback</c>,
    /// <c>max-interval</c> or <c>accessibility-fresh</c> (a text heartbeat without a frame).
    /// </summary>
    public const string CaptureTrigger = "capture.trigger";

    public static IReadOnlyDictionary<string, string> FromDisplay(ScreenCaptureFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Display is null)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [DisplayId] = frame.Display.Id,
            [DisplayName] = frame.Display.Name,
            [DisplayBounds] = string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{frame.Display.Left},{frame.Display.Top},{frame.Display.Width},{frame.Display.Height}"),
            [DisplayPrimary] = frame.Display.IsPrimary ? "true" : "false",
            [DisplayForeground] = frame.IsForegroundDisplay ? "true" : "false"
        };
    }

    /// <summary>Adds the cadence trigger without mutating the caller's dictionary (it may be shared).</summary>
    public static IReadOnlyDictionary<string, string> WithTrigger(
        IReadOnlyDictionary<string, string>? metadata,
        string trigger)
    {
        var copy = metadata is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(metadata, StringComparer.Ordinal);
        copy[CaptureTrigger] = trigger;
        return copy;
    }
}
