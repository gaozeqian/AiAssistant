using AiAssistant.Application.UseCases;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;

namespace AiAssistant.Application.Tests;

[Trait("Category", "Unit")]
public sealed class ProjectRuleMatcherTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Match_ChoosesLowestPriorityRule_AndUsesBrowserMetadata()
    {
        var projects = new Dictionary<string, ProjectDefinition>(StringComparer.Ordinal)
        {
            ["alpha"] = new("alpha", "Alpha", null, false),
            ["beta"] = new("beta", "Beta", null, false)
        };
        var rules = new[]
        {
            new ProjectRule("r1", "alpha", ProjectRuleField.WindowTitle, ProjectRuleMatch.Contains, "Docs", 100, true),
            new ProjectRule("r2", "beta", ProjectRuleField.BrowserHost, ProjectRuleMatch.Contains, "github.com", 10, true)
        };
        var item = Event("Beta", "Docs", new Dictionary<string, string>
        {
            ["browser.host"] = "github.com"
        });

        var match = ProjectRuleMatcher.Match(item, projects, rules);

        Assert.NotNull(match);
        Assert.Equal("beta", match!.Id);
    }

    [Fact]
    public void RegexAndGlob_AreCaseInsensitive_AndInvalidRegexIsRejectedOnValidation()
    {
        var project = new ProjectDefinition("p", "Project", null, false);
        var projects = new Dictionary<string, ProjectDefinition>(StringComparer.Ordinal) { ["p"] = project };
        var regex = new ProjectRule("r", "p", ProjectRuleField.WindowTitle, ProjectRuleMatch.Regex, @"^report-\d+$", 0, true);
        Assert.Equal("p", ProjectRuleMatcher.Match(Event("Rider", "REPORT-42"), projects, [regex])?.Id);

        var glob = new ProjectRule("g", "p", ProjectRuleField.AppName, ProjectRuleMatch.Glob, "ri*", 0, true);
        Assert.Equal("p", ProjectRuleMatcher.Match(Event("Rider", "Main.cs"), projects, [glob])?.Id);

        Assert.Throws<ArgumentException>(() =>
            ProjectRuleMatcher.ValidatePattern(ProjectRuleMatch.Regex, "["));
    }

    private static ActivityEvent Event(
        string app,
        string title,
        IReadOnlyDictionary<string, string>? metadata = null) =>
        new(
            "evt",
            OccurredTimestamp.FromInstant(Now, TimeZoneInfo.Utc),
            SourceKind.WindowActivity,
            app,
            title,
            metadata: metadata);
}
