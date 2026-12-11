using AiAssistant.Core.Domain;

namespace AiAssistant.Application.Ports;

/// <summary>
/// Project taxonomy used by report attribution. Projects and rules are user data, stored in the
/// encrypted database; rule matches themselves are recomputed and only user overrides are persisted.
/// </summary>
public interface IProjectRepository
{
    Task<IReadOnlyList<ProjectDefinition>> ListProjectsAsync(CancellationToken ct);

    Task<IReadOnlyList<ProjectRule>> ListRulesAsync(CancellationToken ct);

    Task<string> CreateProjectAsync(string name, string? description, CancellationToken ct);

    Task<bool> UpdateProjectAsync(
        string projectId,
        string name,
        string? description,
        bool archived,
        CancellationToken ct);

    Task<bool> DeleteProjectAsync(string projectId, CancellationToken ct);

    Task<string> CreateRuleAsync(
        string projectId,
        ProjectRuleField field,
        ProjectRuleMatch match,
        string pattern,
        int priority,
        CancellationToken ct);

    Task<bool> UpdateRuleAsync(
        string ruleId,
        ProjectRuleField field,
        ProjectRuleMatch match,
        string pattern,
        int priority,
        bool enabled,
        CancellationToken ct);

    Task<bool> DeleteRuleAsync(string ruleId, CancellationToken ct);
}
