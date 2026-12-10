using System.Globalization;
using System.Text.RegularExpressions;

namespace AiAssistant.Summarization;

/// <summary>
/// One numbered evidence row offered to the report model. The event id is persisted in the report
/// stats sidecar so the desktop can navigate from a claim back to the exact timeline row.
/// </summary>
internal sealed record ReportEvidenceItem(
    int Number,
    string EventId,
    string LocalDate,
    string LocalTime,
    string AppName,
    string Title,
    string? Summary);

/// <summary>One model claim and the evidence numbers it cites; an empty list is an uncited claim.</summary>
internal sealed record ReportClaimEvidence(
    string Section,
    int Index,
    string Claim,
    IReadOnlyList<int> EvidenceNumbers);

internal sealed record ReportClaimBinding(
    DailyReportDocument Document,
    IReadOnlyList<ReportClaimEvidence> Claims);

/// <summary>
/// Builds the numbered evidence set from the deterministic representative events. The same event
/// set always produces the same numbering, so a regenerated version cites the same rows.
/// </summary>
internal static class ReportEvidenceCatalog
{
    public static IReadOnlyList<ReportEvidenceItem> Build(ActivityDigest digest)
    {
        ArgumentNullException.ThrowIfNull(digest);
        return digest.RepresentativeEvents
            .OrderBy(item => item.Timestamp.OccurredAtUtc)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .Select((item, index) => new ReportEvidenceItem(
                index + 1,
                item.Id,
                item.Timestamp.LocalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                item.Timestamp.ToCapturedLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture),
                item.AppName,
                ReportTimelineBuilder.NormalizeText(item.WindowTitle) ?? string.Empty,
                ReportTimelineBuilder.NormalizeText(item.Summary)
                ?? ReportTimelineBuilder.NormalizeText(item.ExtractedText)))
            .ToArray();
    }
}

/// <summary>
/// Extracts inline <c>[E1]</c> / <c>[E2, E3]</c> citations from model text, drops numbers outside
/// the offered evidence set and appends the surviving markers in deterministic order.
/// </summary>
internal static partial class ReportCitationParser
{
    [GeneratedRegex(@"\[([^\]]*)\]", RegexOptions.CultureInvariant)]
    private static partial Regex BracketRegex();

    [GeneratedRegex(@"E\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EvidenceNumberRegex();

    [GeneratedRegex(@"\s{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex RepeatedSpaceRegex();

    public static (string Text, IReadOnlyList<int> Numbers) Parse(string? raw, int evidenceCount)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (string.Empty, []);
        }

        var numbers = new List<int>();
        var text = BracketRegex().Replace(raw, match =>
        {
            var found = EvidenceNumberRegex().Matches(match.Groups[1].Value);
            if (found.Count == 0)
            {
                return match.Value;
            }

            foreach (Match numberMatch in found)
            {
                if (int.TryParse(numberMatch.Groups[1].Value, CultureInfo.InvariantCulture, out var number) &&
                    number >= 1 &&
                    number <= evidenceCount &&
                    !numbers.Contains(number))
                {
                    numbers.Add(number);
                }
            }

            return string.Empty;
        });

        text = RepeatedSpaceRegex().Replace(text, " ").Trim();
        return (text, numbers.OrderBy(number => number).ToArray());
    }

    public static string WithCitations(string text, IReadOnlyList<int> numbers)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        return numbers.Count == 0
            ? text
            : $"{text.Trim()} {string.Concat(numbers.Select(number => $"[E{number}]"))}";
    }
}

/// <summary>
/// Normalizes every model-facing claim so the Markdown and the stats sidecar agree: citations are
/// validated once, uncited claims are kept but explicitly recorded as uncited, and the desktop can
/// render a warning instead of pretending the claim is backed by evidence.
/// </summary>
internal static class ReportClaimBinder
{
    public static ReportClaimBinding Bind(DailyReportDocument document, IReadOnlyList<ReportEvidenceItem> evidence)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(evidence);

        var claims = new List<ReportClaimEvidence>();
        var max = evidence.Count;

        var overview = ReportCitationParser.Parse(document.Overview, max);
        if (overview.Text.Length > 0)
        {
            claims.Add(new ReportClaimEvidence("overview", 0, overview.Text, overview.Numbers));
        }

        var highlights = new string[document.Highlights.Count];
        for (var index = 0; index < document.Highlights.Count; index++)
        {
            var parsed = ReportCitationParser.Parse(document.Highlights[index], max);
            if (parsed.Text.Length == 0)
            {
                highlights[index] = string.Empty;
                continue;
            }

            highlights[index] = ReportCitationParser.WithCitations(parsed.Text, parsed.Numbers);
            claims.Add(new ReportClaimEvidence("highlights", index, parsed.Text, parsed.Numbers));
        }

        var projects = new ReportProject[document.Projects.Count];
        for (var index = 0; index < document.Projects.Count; index++)
        {
            var project = document.Projects[index];
            var parsed = ReportCitationParser.Parse(project.Summary, max);
            var summary = ReportCitationParser.WithCitations(parsed.Text, parsed.Numbers);
            projects[index] = new ReportProject
            {
                Name = project.Name,
                Summary = summary,
                DurationMinutes = project.DurationMinutes
            };
            if (parsed.Text.Length > 0)
            {
                claims.Add(new ReportClaimEvidence(
                    "projects",
                    index,
                    $"{project.Name}：{parsed.Text}",
                    parsed.Numbers));
            }
        }

        var actions = new List<string>();
        foreach (var action in document.Actions)
        {
            var parsed = ReportCitationParser.Parse(action, max);
            if (parsed.Text.Length == 0 || parsed.Numbers.Count == 0)
            {
                // An action without evidence is exactly the kind of invented todo the report must
                // not carry; unlike prose claims it is dropped instead of merely flagged.
                continue;
            }

            actions.Add(ReportCitationParser.WithCitations(parsed.Text, parsed.Numbers));
            claims.Add(new ReportClaimEvidence("actions", actions.Count - 1, parsed.Text, parsed.Numbers));
        }

        return new ReportClaimBinding(
            document with
            {
                Overview = ReportCitationParser.WithCitations(overview.Text, overview.Numbers),
                Highlights = highlights.Where(item => item.Length > 0).ToArray(),
                Projects = projects,
                Actions = actions
            },
            claims);
    }
}
