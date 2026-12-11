namespace AiAssistant.Core.Domain;

/// <summary>Fields a project rule can inspect on a captured event.</summary>
public enum ProjectRuleField
{
    AppName = 0,
    WindowTitle = 1,
    BrowserHost = 2,
    BrowserPath = 3,
    FileName = 4,
    Extension = 5
}

/// <summary>Rule matching strategy. Regex is validated with a timeout before it is stored.</summary>
public enum ProjectRuleMatch
{
    Contains = 0,
    Regex = 1,
    Glob = 2
}

public sealed record ProjectDefinition(
    string Id,
    string Name,
    string? Description,
    bool Archived);

public sealed record ProjectRule(
    string Id,
    string ProjectId,
    ProjectRuleField Field,
    ProjectRuleMatch Match,
    string Pattern,
    int Priority,
    bool Enabled);

public enum ProjectAttributionMethod
{
    Rule = 0,
    Model = 1,
    User = 2
}

public sealed record ProjectAttribution(
    string EventId,
    string ProjectId,
    ProjectAttributionMethod Method,
    string? RuleId,
    double Confidence);
