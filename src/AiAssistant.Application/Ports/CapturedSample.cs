using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;

namespace AiAssistant.Application.Ports;

public sealed record CapturedSample(
    OccurredTimestamp Timestamp,
    SourceKind Source,
    string AppName,
    string WindowTitle,
    string? ExtractedText = null,
    byte[]? RawMediaBytes = null,
    ContentKind? MediaKind = null,
    ulong? PerceptualHash = null,
    nint NativeWindowHandle = 0,
    IReadOnlyDictionary<string, string>? Metadata = null,
    /// <summary>
    /// Windows whose pixels are inside <see cref="RawMediaBytes"/> when the adapter cannot name one
    /// owner. The privacy blacklist drops the sample when any of them matches, so a composite capture
    /// (xdg-desktop-portal stream) can never store a blacklisted application.
    /// </summary>
    IReadOnlyList<ScreenCaptureWindowRef>? VisibleWindows = null);
