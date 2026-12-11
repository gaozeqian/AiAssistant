namespace AiAssistant.Application.Ports;

/// <summary>
/// Output audience for the presentation layer. This never rewrites the stored report; it only
/// selects which canonical sections are shown and which are kept for the reader. Model-level tone
/// rewriting is intentionally out of scope until the evidence binding can be preserved.
/// </summary>
public enum ReportAudience
{
    PersonalReview = 0,
    TeamUpdate = 1,
    ClientProgress = 2
}
