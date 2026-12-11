using AiAssistant.Application.UseCases;
using AiAssistant.Core.Domain;

namespace AiAssistant.Summarization;

public sealed record ProjectDigestEntry(
    string ProjectId,
    string ProjectName,
    int EventCount,
    int ActiveMinutes,
    IReadOnlyList<string> TopTitles);

public sealed record ProjectDigest(IReadOnlyList<ProjectDigestEntry> Projects)
{
    public static ProjectDigest Empty { get; } = new([]);

    public bool HasProjects => Projects.Count > 0;
}

/// <summary>
/// Deterministic project rollup for the report prompt and the degraded report. It never calls a
/// model; unmatched events simply stay outside the project table.
/// </summary>
public static class ProjectDigestBuilder
{
    private const int MaxTitleLength = 80;
    private const int MaxTitlesPerProject = 3;

    public static ProjectDigest Build(
        IReadOnlyList<ActivityEvent> events,
        IReadOnlyList<ProjectDefinition> projects,
        IReadOnlyList<ProjectRule> rules,
        IReadOnlyDictionary<string, ProjectAttribution>? attributions = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentNullException.ThrowIfNull(rules);
        if (projects.Count == 0)
        {
            return ProjectDigest.Empty;
        }

        var byId = projects.ToDictionary(project => project.Id, StringComparer.Ordinal);
        var accumulators = new Dictionary<string, Accumulator>(StringComparer.Ordinal);
        foreach (var item in events)
        {
            ProjectDefinition? project = null;
            if (attributions is not null &&
                attributions.TryGetValue(item.Id, out var attribution) &&
                byId.TryGetValue(attribution.ProjectId, out var attributedProject) &&
                !attributedProject.Archived)
            {
                project = attributedProject;
            }

            project ??= ProjectRuleMatcher.Match(item, byId, rules);
            if (project is null)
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

        return new ProjectDigest(
            accumulators.Values
                .OrderByDescending(accumulator => accumulator.ActiveMinutes)
                .ThenByDescending(accumulator => accumulator.EventCount)
                .ThenBy(accumulator => accumulator.Project.Name, StringComparer.OrdinalIgnoreCase)
                .Select(accumulator => accumulator.ToEntry())
                .ToArray());
    }

    private sealed class Accumulator(ProjectDefinition project)
    {
        private readonly Dictionary<string, int> _titleCounts = new(StringComparer.Ordinal);

        public ProjectDefinition Project { get; } = project;

        public int EventCount { get; private set; }

        public int ActiveMinutes { get; private set; }

        public void Add(ActivityEvent item)
        {
            EventCount++;
            ActiveMinutes += DurationMinutes(item);
            var title = item.WindowTitle?.Trim();
            if (!string.IsNullOrEmpty(title))
            {
                var normalized = title.Length <= MaxTitleLength ? title : title[..MaxTitleLength] + "…";
                _titleCounts[normalized] = _titleCounts.GetValueOrDefault(normalized) + 1;
            }
        }

        public ProjectDigestEntry ToEntry() =>
            new(
                Project.Id,
                Project.Name,
                EventCount,
                ActiveMinutes,
                _titleCounts
                    .OrderByDescending(pair => pair.Value)
                    .ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                    .Take(MaxTitlesPerProject)
                    .Select(pair => pair.Key)
                    .ToArray());

        private static int DurationMinutes(ActivityEvent item)
        {
            if (item.EndedAtUtc is not { } ended || ended <= item.Timestamp.OccurredAtUtc)
            {
                return 1;
            }

            var minutes = (int)Math.Round((ended - item.Timestamp.OccurredAtUtc).TotalMinutes);
            return Math.Clamp(minutes, 1, 120);
        }
    }
}
