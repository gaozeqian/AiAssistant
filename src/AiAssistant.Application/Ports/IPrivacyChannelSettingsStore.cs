namespace AiAssistant.Application.Ports;

/// <summary>
/// Persisted on/off choice of the two opt-in evidence channels. Defaults mirror the documented
/// behaviour: meeting transcription off, browser tab ingest on (still gated by the loopback endpoint).
/// </summary>
public sealed record PrivacyChannelSettings(bool MeetingTranscriptionEnabled, bool BrowserTabIngestEnabled)
{
    public static PrivacyChannelSettings Default { get; } = new(
        MeetingTranscriptionEnabled: false,
        BrowserTabIngestEnabled: true);
}

/// <summary>Stores the desktop「隐私与控制」channel switches so they survive a restart.</summary>
public interface IPrivacyChannelSettingsStore
{
    PrivacyChannelSettings Load();

    Task SaveAsync(PrivacyChannelSettings settings, CancellationToken ct);
}
