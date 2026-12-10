using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiAssistant.Summarization;

public sealed record DailyReportDocument
{
    [JsonPropertyName("overview")]
    public string Overview { get; init; } = string.Empty;

    [JsonPropertyName("highlights")]
    public IReadOnlyList<string> Highlights { get; init; } = [];

    [JsonPropertyName("projects")]
    public IReadOnlyList<ReportProject> Projects { get; init; } = [];

    /// <summary>Optional 0-5 next actions; each surviving action must cite evidence.</summary>
    [JsonPropertyName("actions")]
    public IReadOnlyList<string> Actions { get; init; } = [];

    /// <summary>
    /// Optional on purpose: the runner merges this with the deterministic timeline and fills every
    /// slot the model left out, so a missing timeline must not invalidate the whole report.
    /// </summary>
    [JsonPropertyName("timeline")]
    public IReadOnlyList<ReportTimelineItem> Timeline { get; init; } = [];

    [JsonPropertyName("standup")]
    public ReportStandup Standup { get; init; } = new();
}

public sealed class ReportProject
{
    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("summary")]
    public string Summary { get; init; } = string.Empty;

    [JsonPropertyName("durationMinutes")]
    public int DurationMinutes { get; init; }
}

public sealed class ReportTimelineItem
{
    [JsonPropertyName("time")]
    public string Time { get; init; } = string.Empty;

    [JsonPropertyName("activity")]
    public string Activity { get; init; } = string.Empty;
}

public sealed class ReportStandup
{
    [JsonPropertyName("yesterday")]
    public string Yesterday { get; init; } = string.Empty;

    [JsonPropertyName("today")]
    public string Today { get; init; } = string.Empty;

    [JsonPropertyName("blockers")]
    public IReadOnlyList<string> Blockers { get; init; } = [];
}

public static class ReportJsonSchema
{
    public const string SchemaDescription = """
        {
          "overview": "一段 80-200 字的中文总结，可在句末附证据编号如 [E1]",
          "highlights": ["3-6 条关键成果，每条句末必须附证据编号如 [E1]"],
          "projects": [{"name": "项目或主题", "summary": "进展，句末必须附证据编号如 [E2]", "durationMinutes": 60}],
          "actions": ["0-5 条下一步行动，每条句末必须附证据编号如 [E1]；没有可执行事项时为空数组"],
          "timeline": [{"time": "HH:mm", "activity": "该时段的主要活动"}]  // 可为空数组
          "standup": {"yesterday": "昨天完成", "today": "今天计划", "blockers": ["阻塞项"]}
        }
        """;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static bool TryParse(string raw, out DailyReportDocument? document, out string error)
    {
        document = null;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "empty";
            return false;
        }

        var start = raw.IndexOf('{');
        var end = raw.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            error = "no-json-object";
            return false;
        }

        try
        {
            document = JsonSerializer.Deserialize<DailyReportDocument>(raw[start..(end + 1)], Options);
        }
        catch (JsonException)
        {
            error = "invalid-json";
            return false;
        }

        if (document is null)
        {
            error = "schema-violation";
            return false;
        }

        // System.Text.Json replaces non-nullable defaults with JSON nulls, so normalize before
        // validating: a null list or standup must not turn into a NullReferenceException later.
        document = document with
        {
            Overview = (document.Overview ?? string.Empty).Trim(),
            Highlights = document.Highlights is { Count: > 0 }
                ? document.Highlights
                : [],
            Projects = document.Projects ?? [],
            Actions = (document.Actions ?? [])
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .ToArray(),
            Timeline = (document.Timeline ?? [])
                .Where(item => !string.IsNullOrWhiteSpace(item.Activity))
                .ToArray(),
            Standup = new ReportStandup
            {
                Yesterday = document.Standup?.Yesterday ?? string.Empty,
                Today = document.Standup?.Today ?? string.Empty,
                Blockers = document.Standup?.Blockers ?? []
            }
        };

        // Standup.today may legitimately be empty: the prompt tells the model to use empty
        // strings/arrays for plans it cannot infer from activity data, so it must not be required.
        // Timeline is optional as well: the deterministic timeline covers every uncovered slot.
        if (document.Overview.Length == 0 ||
            document.Highlights.Count == 0 ||
            document.Projects.Any(project => string.IsNullOrWhiteSpace(project.Name) || project.DurationMinutes < 0))
        {
            error = "schema-violation";
            document = null;
            return false;
        }

        return true;
    }
}
