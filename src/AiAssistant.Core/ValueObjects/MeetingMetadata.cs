namespace AiAssistant.Core.ValueObjects;

/// <summary>
/// Metadata keys written on ordinary activity rows so a user can anchor a meeting without a new
/// table: the encrypted event keeps its original text/media and only gains one boolean marker.
/// </summary>
public static class MeetingMetadata
{
    public const string ManualKey = "meeting.manual";
    public const string ManualValue = "true";

    public static bool IsManual(IReadOnlyDictionary<string, string>? metadata) =>
        metadata is not null &&
        metadata.TryGetValue(ManualKey, out var value) &&
        string.Equals(value, ManualValue, StringComparison.Ordinal);
}
