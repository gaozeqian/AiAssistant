using System.Text.RegularExpressions;
using AiAssistant.Core.Domain;

namespace AiAssistant.Application.UseCases;

public sealed record ProjectRuleMatchResult(ProjectDefinition Project, ProjectRule Rule);

/// <summary>
/// Deterministic, first-match-wins project rules. Rules are evaluated by priority then specificity
/// so the same event set always yields the same attribution.
/// </summary>
public static class ProjectRuleMatcher
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(120);

    public static ProjectDefinition? Match(
        ActivityEvent item,
        IReadOnlyDictionary<string, ProjectDefinition> projects,
        IReadOnlyList<ProjectRule> rules) =>
        MatchWithRule(item, projects, rules)?.Project;

    public static ProjectRuleMatchResult? MatchWithRule(
        ActivityEvent item,
        IReadOnlyDictionary<string, ProjectDefinition> projects,
        IReadOnlyList<ProjectRule> rules)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentNullException.ThrowIfNull(rules);

        foreach (var rule in rules
                     .Where(rule => rule.Enabled)
                     .Where(rule => projects.TryGetValue(rule.ProjectId, out var project) && !project.Archived)
                     .OrderBy(rule => rule.Priority)
                     .ThenByDescending(rule => rule.Pattern.Length)
                     .ThenBy(rule => projects[rule.ProjectId].Name, StringComparer.OrdinalIgnoreCase))
        {
            var value = FieldValue(item, rule.Field);
            if (value is null)
            {
                continue;
            }

            if (Matches(value, rule))
            {
                return new ProjectRuleMatchResult(projects[rule.ProjectId], rule);
            }
        }

        return null;
    }

    public static string? FieldValue(ActivityEvent item, ProjectRuleField field)
    {
        ArgumentNullException.ThrowIfNull(item);
        return field switch
        {
            ProjectRuleField.AppName => item.AppName,
            ProjectRuleField.WindowTitle => item.WindowTitle,
            ProjectRuleField.BrowserHost => Metadata(item, "browser.host"),
            ProjectRuleField.BrowserPath => Metadata(item, "browser.path"),
            ProjectRuleField.FileName => Metadata(item, "fileName"),
            ProjectRuleField.Extension => Metadata(item, "extension"),
            _ => null
        };
    }

    public static void ValidatePattern(ProjectRuleMatch match, string pattern)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        if (match == ProjectRuleMatch.Contains)
        {
            return;
        }

        try
        {
            _ = BuildRegex(match, pattern);
        }
        catch (ArgumentException ex)
        {
            throw new ArgumentException("规则格式无效，请检查正则或通配符。", nameof(pattern), ex);
        }
    }

    private static bool Matches(string value, ProjectRule rule) => rule.Match switch
    {
        ProjectRuleMatch.Contains => value.Contains(rule.Pattern, StringComparison.OrdinalIgnoreCase),
        ProjectRuleMatch.Regex => SafeRegexIsMatch(value, rule.Pattern),
        ProjectRuleMatch.Glob => SafeRegexIsMatch(value, GlobToRegex(rule.Pattern)),
        _ => false
    };

    private static bool SafeRegexIsMatch(string value, string pattern)
    {
        try
        {
            return Regex.IsMatch(
                value,
                pattern,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                RegexTimeout);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static Regex BuildRegex(ProjectRuleMatch match, string pattern) =>
        match == ProjectRuleMatch.Glob
            ? new Regex(
                GlobToRegex(pattern),
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                RegexTimeout)
            : new Regex(
                pattern,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                RegexTimeout);

    private static string GlobToRegex(string pattern)
    {
        var escaped = Regex.Escape(pattern);
        return "^" + escaped.Replace("\\*", ".*", StringComparison.Ordinal)
            .Replace("\\?", ".", StringComparison.Ordinal) + "$";
    }

    private static string? Metadata(ActivityEvent item, string key) =>
        item.Metadata.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : null;
}
