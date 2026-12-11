using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;

namespace AiAssistant.Application.UseCases;

public sealed record ProjectSummaryEntry(
    string ProjectId,
    string ProjectName,
    int EventCount,
    int ActiveMinutes,
    IReadOnlyList<string> TopTitles);

public sealed record ProjectSummary(
    DateOnly FromDate,
    DateOnly ToDate,
    int TotalEvents,
    IReadOnlyList<ProjectSummaryEntry> Projects);

/// <summary>
/// Read-only project rollup for the local MCP surface. It applies the same precedence as report
/// attribution (user correction, then rule match, then a stored model suggestion) and never returns
/// raw event text or media.
/// </summary>
public sealed class ProjectSummaryService(
    IEventRepository events,
    IProjectRepository projects,
    IProjectAttributionRepository? attributions = null)
{
    private const int MaxEvents = 10_000;

    public async Task<ProjectSummary> GetAsync(
        DateOnly fromDate,
        DateOnly toDate,
        string? projectFilter,
        CancellationToken ct = default)
    {
        if (toDate < fromDate)
        {
            (fromDate, toDate) = (toDate, fromDate);
        }

        var definitions = await projects.ListProjectsAsync(ct);
        var rules = await projects.ListRulesAsync(ct);
        var byId = definitions.ToDictionary(project => project.Id, StringComparer.Ordinal);
        var collected = new List<(ActivityEvent Event, ProjectDefinition? RuleProject)>();
        var total = 0;

        await foreach (var item in events.QueryAsync(
                           new EventQuery(
                               FromLocalDate: fromDate,
                               ToLocalDate: toDate,
                               Limit: MaxEvents),
                           ct))
        {
            total++;
            collected.Add((item, ProjectRuleMatcher.Match(item, byId, rules)));
        }

        var persisted = attributions is null
            ? new Dictionary<string, ProjectAttribution>(StringComparer.Ordinal)
            : await attributions.GetForEventsAsync(
                collected.Select(pair => pair.Event.Id).ToArray(),
                ct);

        var accumulators = new Dictionary<string, Accumulator>(StringComparer.Ordinal);
        foreach (var (item, ruleProject) in collected)
        {
            var project = ResolveProject(item.Id, ruleProject, persisted, byId);
            if (project is null)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(projectFilter) &&
                !string.Equals(project.Id, projectFilter, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(project.Name, projectFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!accumulators.TryGetValue(project.Id, out var accumulator))
            {
                accumulator = new Accumulator(project);
                accumulators[project.Id] = accumulator;
            }

            accumulator.Add(item);
        }

        return new ProjectSummary(
            fromDate,
            toDate,
            total,
            accumulators.Values
                .OrderByDescending(item => item.ActiveMinutes)
                .ThenByDescending(item => item.EventCount)
                .ThenBy(item => item.Project.Name, StringComparer.OrdinalIgnoreCase)
                .Select(item => item.ToEntry())
                .ToArray());
    }

    private static ProjectDefinition? ResolveProject(
        string eventId,
        ProjectDefinition? ruleProject,
        IReadOnlyDictionary<string, ProjectAttribution> persisted,
        Dictionary<string, ProjectDefinition> byId)
    {
        if (persisted.TryGetValue(eventId, out var stored) &&
            byId.TryGetValue(stored.ProjectId, out var storedProject))
        {
            // User corrections outrank rules; a stored model suggestion fills a rule gap.
            if (stored.Method == ProjectAttributionMethod.User ||
                (stored.Method == ProjectAttributionMethod.Model && ruleProject is null))
            {
                return storedProject;
            }
        }

        return ruleProject;
    }

    private sealed class Accumulator(ProjectDefinition project)
    {
        private readonly Dictionary<string, int> _titles = new(StringComparer.Ordinal);

        public ProjectDefinition Project { get; } = project;

        public int EventCount { get; private set; }

        public int ActiveMinutes { get; private set; }

        public void Add(ActivityEvent item)
        {
            EventCount++;
            ActiveMinutes += item.EndedAtUtc is { } ended && ended > item.Timestamp.OccurredAtUtc
                ? Math.Clamp((int)Math.Round((ended - item.Timestamp.OccurredAtUtc).TotalMinutes), 1, 120)
                : 1;
            var title = item.WindowTitle?.Trim();
            if (!string.IsNullOrEmpty(title))
            {
                _titles[title] = _titles.GetValueOrDefault(title) + 1;
            }
        }

        public ProjectSummaryEntry ToEntry() =>
            new(
                Project.Id,
                Project.Name,
                EventCount,
                ActiveMinutes,
                _titles.OrderByDescending(pair => pair.Value)
                    .ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                    .Take(3)
                    .Select(pair => pair.Key)
                    .ToArray());
    }
}
