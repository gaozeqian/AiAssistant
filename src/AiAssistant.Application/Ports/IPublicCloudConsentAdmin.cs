namespace AiAssistant.Application.Ports;

/// <summary>
/// Explicit runtime consent for sending event-derived text to a public-cloud endpoint.
/// Selecting a public tier in configuration is not consent; the user must grant it here.
/// Consent is revocable and intentionally session-scoped.
/// </summary>
public interface IPublicCloudConsentAdmin
{
    bool IsGranted { get; }
    DateTimeOffset? ConfirmedAtUtc { get; }
    string? Confirmation { get; }
    void Grant(string confirmation);
    void Revoke();
}
