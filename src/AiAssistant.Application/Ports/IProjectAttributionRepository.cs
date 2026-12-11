using AiAssistant.Core.Domain;

namespace AiAssistant.Application.Ports;

/// <summary>
/// Persisted attributions. Precedence is enforced by the store: User &gt; Rule &gt; Model. A model
/// result can never overwrite a rule or a user correction.
/// </summary>
public interface IProjectAttributionRepository
{
    Task<IReadOnlyDictionary<string, ProjectAttribution>> GetForEventsAsync(
        IReadOnlyCollection<string> eventIds,
        CancellationToken ct);

    Task<bool> UpsertAsync(ProjectAttribution attribution, CancellationToken ct);

    Task<bool> DeleteAsync(string eventId, CancellationToken ct);
}
