using System.Globalization;
using System.Text;
using System.Text.Json;
using AiAssistant.Application.Ports;
using AiAssistant.Application.UseCases;
using AiAssistant.Core.Domain;
using Microsoft.Extensions.Logging;

namespace AiAssistant.Summarization;

public sealed record ProjectAttributionOptions(
    int BatchSize = 25,
    int MaxBatches = 4,
    double MinConfidence = 0.6);

/// <summary>
/// Rules first, then a local-model suggestion for unmatched events. User corrections are never
/// overwritten, and a model result cannot overwrite a rule. Model failures degrade to rules only.
/// </summary>
public sealed class ProjectAttributionService(
    IProjectRepository projects,
    IProjectAttributionRepository attributions,
    IModelGateway model,
    ILogger<ProjectAttributionService> logger,
    ModelEndpointTier tier = ModelEndpointTier.LocalOffline,
    ProjectAttributionOptions? options = null)
{
    private readonly ProjectAttributionOptions _options = options ?? new ProjectAttributionOptions();

    public async Task<IReadOnlyDictionary<string, ProjectAttribution>> AttributeAsync(
        IReadOnlyList<ActivityEvent> events,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(events);
        var result = new Dictionary<string, ProjectAttribution>(StringComparer.Ordinal);
        if (events.Count == 0)
        {
            return result;
        }

        var definitions = await projects.ListProjectsAsync(ct);
        var rules = await projects.ListRulesAsync(ct);
        var byId = definitions
            .Where(project => !project.Archived)
            .ToDictionary(project => project.Id, StringComparer.Ordinal);
        if (byId.Count == 0)
        {
            return result;
        }

        var persisted = await attributions.GetForEventsAsync(
            events.Select(item => item.Id).ToArray(),
            ct);
        var unmatched = new List<ActivityEvent>();
        foreach (var item in events)
        {
            if (persisted.TryGetValue(item.Id, out var stored) &&
                stored.Method == ProjectAttributionMethod.User)
            {
                result[item.Id] = stored;
                continue;
            }

            var matched = ProjectRuleMatcher.MatchWithRule(item, byId, rules);
            if (matched is not null)
            {
                var attribution = new ProjectAttribution(
                    item.Id,
                    matched.Project.Id,
                    ProjectAttributionMethod.Rule,
                    matched.Rule.Id,
                    1.0);
                await attributions.UpsertAsync(attribution, ct);
                result[item.Id] = attribution;
                continue;
            }

            if (stored is not null && stored.Method == ProjectAttributionMethod.Model)
            {
                result[item.Id] = stored;
                continue;
            }

            unmatched.Add(item);
        }

        if (unmatched.Count == 0 ||
            !model.Capability.IsOperational ||
            byId.Count == 0)
        {
            return result;
        }

        var batches = unmatched
            .Chunk(Math.Clamp(_options.BatchSize, 1, 50))
            .Take(Math.Clamp(_options.MaxBatches, 0, 20));
        foreach (var batch in batches)
        {
            ct.ThrowIfCancellationRequested();
            var suggestions = await SuggestAsync(batch, definitions, ct);
            foreach (var suggestion in suggestions)
            {
                if (suggestion.Confidence < _options.MinConfidence ||
                    !result.TryAdd(suggestion.EventId, suggestion))
                {
                    continue;
                }

                var written = await attributions.UpsertAsync(suggestion, ct);
                if (!written)
                {
                    result.Remove(suggestion.EventId);
                }
            }
        }

        return result;
    }

    private async Task<IReadOnlyList<ProjectAttribution>> SuggestAsync(
        IReadOnlyList<ActivityEvent> batch,
        IReadOnlyList<ProjectDefinition> definitions,
        CancellationToken ct)
    {
        var prompt = BuildPrompt(batch, definitions);
        try
        {
            var response = await model.CompleteAsync(
                new ModelCompletionRequest(
                    "你是本地活动项目归因器。只根据给定事件与项目名给出归属，不确定时省略。只输出 JSON，不要 Markdown。",
                    prompt,
                    Tier: tier,
                    Purpose: "project-attribution",
                    Temperature: 0,
                    MaxOutputTokens: 1_500),
                ct);
            return Parse(response.Text, batch, definitions);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Project attribution model call degraded with {ExceptionType}.", ex.GetType().Name);
            return [];
        }
    }

    private static string BuildPrompt(
        IReadOnlyList<ActivityEvent> batch,
        IReadOnlyList<ProjectDefinition> definitions)
    {
        var builder = new StringBuilder();
        builder.AppendLine("已知项目（只能使用这些名称）：");
        foreach (var project in definitions.Where(project => !project.Archived).Take(30))
        {
            var description = string.IsNullOrWhiteSpace(project.Description)
                ? string.Empty
                : $"：{project.Description}";
            builder.AppendLine(project.Name + description);
        }

        builder.AppendLine("事件：");
        foreach (var item in batch)
        {
            var text = (item.Summary ?? item.ExtractedText ?? string.Empty)
                .Replace('\r', ' ')
                .Replace('\n', ' ');
            if (text.Length > 120)
            {
                text = text[..120];
            }

            builder.AppendLine(
                CultureInfo.InvariantCulture,
                $"- {item.Id} | {item.AppName} | {item.WindowTitle} | {text}");
        }

        builder.AppendLine(
            """输出 JSON：{"attributions":[{"eventId":"事件ID","project":"已知项目名","confidence":0.0}]}；无法判断的事件不要输出。""");
        return builder.ToString();
    }

    private static List<ProjectAttribution> Parse(
        string raw,
        IReadOnlyList<ActivityEvent> batch,
        IReadOnlyList<ProjectDefinition> definitions)
    {
        var known = definitions
            .Where(project => !project.Archived)
            .ToDictionary(project => project.Name, project => project.Id, StringComparer.OrdinalIgnoreCase);
        var batchIds = batch.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var results = new List<ProjectAttribution>();
        var start = raw.IndexOf('{');
        var end = raw.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return results;
        }

        try
        {
            using var document = JsonDocument.Parse(raw[start..(end + 1)]);
            if (!document.RootElement.TryGetProperty("attributions", out var items) ||
                items.ValueKind != JsonValueKind.Array)
            {
                return results;
            }

            foreach (var item in items.EnumerateArray())
            {
                var eventId = ReadString(item, "eventId");
                var projectName = ReadString(item, "project");
                if (!batchIds.Contains(eventId) ||
                    !known.TryGetValue(projectName, out var projectId) ||
                    !TryReadConfidence(item, out var confidence))
                {
                    continue;
                }

                results.Add(new ProjectAttribution(
                    eventId,
                    projectId,
                    ProjectAttributionMethod.Model,
                    RuleId: null,
                    confidence));
            }
        }
        catch (JsonException)
        {
            // A model that returns prose degrades to rules only.
        }

        return results;
    }

    private static string ReadString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static bool TryReadConfidence(JsonElement element, out double confidence)
    {
        confidence = 0;
        return element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty("confidence", out var value) &&
               value.ValueKind == JsonValueKind.Number &&
               value.TryGetDouble(out confidence) &&
               confidence is >= 0 and <= 1;
    }
}
