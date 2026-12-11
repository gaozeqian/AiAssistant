using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;

namespace AiAssistant.Application.UseCases;

/// <summary>User-facing project correction for one timeline event; writes a User attribution.</summary>
public sealed class ProjectCorrectionUseCase(
    IProjectRepository projects,
    IProjectAttributionRepository attributions)
{
    public Task<IReadOnlyList<ProjectDefinition>> ListProjectsAsync(CancellationToken ct = default) =>
        projects.ListProjectsAsync(ct);

    public async Task<ProjectAttribution?> GetAsync(string eventId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventId);
        var items = await attributions.GetForEventsAsync([eventId], ct);
        return items.TryGetValue(eventId, out var attribution) ? attribution : null;
    }

    public Task<bool> AssignAsync(string eventId, string projectId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventId);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        return attributions.UpsertAsync(
            new ProjectAttribution(eventId, projectId, ProjectAttributionMethod.User, null, 1.0),
            ct);
    }

    public Task<bool> ClearAsync(string eventId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventId);
        return attributions.DeleteAsync(eventId, ct);
    }
}
