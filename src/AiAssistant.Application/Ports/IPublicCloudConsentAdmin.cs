namespace AiAssistant.Application.Ports;

/// <summary>
/// One grant or revoke in the public-cloud consent audit trail. History is metadata only: it
/// records when consent changed and the explanatory text, never the data that was sent.
/// </summary>
public sealed record PublicCloudConsentAuditEntry(
    DateTimeOffset OccurredAtUtc,
    bool Granted,
    string Detail);

/// <summary>
/// Explicit runtime consent for sending event-derived text to a public-cloud endpoint.
/// Selecting a public tier in configuration is not consent; the user must grant it here.
/// Consent is revocable and intentionally session-scoped; the audit trail survives restarts.
/// </summary>
public interface IPublicCloudConsentAdmin
{
    bool IsGranted { get; }
    DateTimeOffset? ConfirmedAtUtc { get; }
    string? Confirmation { get; }

    /// <summary>Newest-first consent audit trail, including entries loaded from previous runs.</summary>
    IReadOnlyList<PublicCloudConsentAuditEntry> History { get; }

    /// <summary>Raised after a grant or revoke so the UI and the persistence bridge can refresh.</summary>
    event EventHandler? Changed;

    void Grant(string confirmation);
    void Revoke();
}
