namespace AiAssistant.Application.Ports;

/// <summary>
/// The two opt-in evidence channels that started life as environment variables only. Both are owned
/// by the desktop 「隐私与控制」page now; the port keeps the page independent of the modules that
/// actually consume the flags.
/// </summary>
public enum PrivacyChannel
{
    /// <summary>Microphone audio transcribed by the local ASR engine (off by default).</summary>
    MeetingTranscription,

    /// <summary>Browser extension reports through <c>/ingest/browser-tab</c> (on by default).</summary>
    BrowserTabIngest
}

/// <summary>
/// Effective state of one channel. <see cref="LockedByEnvironment"/> means an environment variable was
/// set at startup and owns the decision, so the desktop switch must stay inert and explain why.
/// </summary>
public sealed record PrivacyChannelState(bool Enabled, bool LockedByEnvironment, string Detail);

/// <summary>
/// Applies the channel switches at runtime: the live option object changes immediately, the choice is
/// persisted for the next start, and a microphone-backed channel starts or stops its subscription.
/// </summary>
public interface IPrivacyChannelControl
{
    PrivacyChannelState GetState(PrivacyChannel channel);

    /// <summary>
    /// Switches one channel. A channel pinned by an environment variable is left untouched; callers
    /// must read <see cref="GetState"/> afterwards instead of assuming the request was applied.
    /// </summary>
    Task SetEnabledAsync(PrivacyChannel channel, bool enabled, CancellationToken ct = default);
}
