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
    // Identifies one capture fan-out (a single capture call across every display). Samples that share
    // it also share the coordinator's per-round text-extraction budget; null means the sample is
    // processed on its own and only the per-sample timeout applies.
    string? CaptureRoundId = null);
