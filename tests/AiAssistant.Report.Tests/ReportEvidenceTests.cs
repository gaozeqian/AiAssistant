using AiAssistant.Summarization;

namespace AiAssistant.Report.Tests;

[Trait("Category", "Unit")]
public sealed class ReportEvidenceTests
{
    [Fact]
    public void CitationParser_KeepsValidNumbers_DropsInvalidNumbersAndNonEvidenceBrackets()
    {
        var (text, numbers) = ReportCitationParser.Parse("完成迁移 [E1][E3, E99] [备注] [E2]", 3);

        Assert.Equal("完成迁移 [备注]", text);
        Assert.Equal(new[] { 1, 2, 3 }, numbers);
    }

    [Fact]
    public void CitationParser_HandlesCommaSeparatedMarkers_AndDeduplicates()
    {
        var (text, numbers) = ReportCitationParser.Parse("联调完成 [E2, E1] [E2]", 5);

        Assert.Equal("联调完成", text);
        Assert.Equal(new[] { 1, 2 }, numbers);
        Assert.Equal("联调完成 [E1][E2]", ReportCitationParser.WithCitations(text, numbers));
    }

    [Fact]
    public void ClaimBinder_DropsUncitedActionsAndKeepsCitedOnes()
    {
        var document = new DailyReportDocument
        {
            Overview = "概览 [E1]",
            Highlights = ["有证据 [E1]"],
            Actions = ["补充测试 [E2]", "没有证据的待办"]
        };
        var evidence = new[]
        {
            new ReportEvidenceItem(1, "e1", "2026-11-20", "09:00", "Rider", "Main.cs", null),
            new ReportEvidenceItem(2, "e2", "2026-11-20", "09:10", "Rider", "Tests.cs", null)
        };

        var binding = ReportClaimBinder.Bind(document, evidence);

        Assert.Equal(new[] { "补充测试 [E2]" }, binding.Document.Actions);
        var actionClaim = Assert.Single(binding.Claims, claim => claim.Section == "actions");
        Assert.Equal(new[] { 2 }, actionClaim.EvidenceNumbers);
    }

    [Fact]
    public void ClaimBinder_RecordsUncitedClaimsInsteadOfDroppingThemSilently()
    {
        var document = new DailyReportDocument
        {
            Overview = "概览 [E1]",
            Highlights = ["有证据 [E1]", "无证据"],
            Projects =
            [
                new ReportProject { Name = "AiAssistant", Summary = "进展 [E2]", DurationMinutes = 30 }
            ]
        };
        var evidence = new[]
        {
            new ReportEvidenceItem(1, "e1", "2026-11-20", "09:00", "Rider", "Main.cs", null),
            new ReportEvidenceItem(2, "e2", "2026-11-20", "09:10", "Rider", "Tests.cs", null)
        };

        var binding = ReportClaimBinder.Bind(document, evidence);

        Assert.Equal("有证据 [E1]", binding.Document.Highlights[0]);
        Assert.Equal("无证据", binding.Document.Highlights[1]);
        Assert.Equal("进展 [E2]", binding.Document.Projects[0].Summary);
        Assert.Equal(4, binding.Claims.Count);
        Assert.Equal(new[] { 1 }, binding.Claims[1].EvidenceNumbers);
        Assert.Empty(binding.Claims[2].EvidenceNumbers);
        Assert.Equal(new[] { 2 }, binding.Claims[3].EvidenceNumbers);
    }
}
