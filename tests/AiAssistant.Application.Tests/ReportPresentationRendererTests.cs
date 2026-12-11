using AiAssistant.Application.Ports;
using AiAssistant.Application.UseCases;

namespace AiAssistant.Application.Tests;

[Trait("Category", "Unit")]
public sealed class ReportPresentationRendererTests
{
    private const string Markdown = """
        # 2026年12月09日 活动日报

        ## 概览
        完成了迁移方案。

        ## 时间线
        - `09:00` Rider

        ## 每日统计
        | 日期 | 事件数 |
        |---|---|
        | 2026-12-09 | 12 |

        ## 站会视图
        - **昨天完成**：迁移方案
        - **今天计划**：评审
        """;

    [Fact]
    public void DailyTemplateWithAllSections_ReturnsTheCanonicalMarkdown()
    {
        var rendered = ReportPresentationRenderer.Render(
            Markdown,
            ReportTemplateKind.Daily,
            includeSummary: true,
            includeTimeline: true,
            includeStats: true,
            includeStandup: true);

        Assert.Equal(Markdown, rendered);
    }

    [Fact]
    public void SectionToggles_DropOnlyTheirSections()
    {
        var rendered = ReportPresentationRenderer.Render(
            Markdown,
            ReportTemplateKind.Daily,
            includeSummary: true,
            includeTimeline: false,
            includeStats: false,
            includeStandup: false);

        Assert.Contains("## 概览", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("## 时间线", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("## 每日统计", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("## 站会视图", rendered, StringComparison.Ordinal);
        Assert.StartsWith("# 2026年12月09日 活动日报", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void StandupTemplate_KeepsOnlyTheStandupSection()
    {
        var rendered = ReportPresentationRenderer.Render(
            Markdown,
            ReportTemplateKind.Standup,
            includeSummary: true,
            includeTimeline: true,
            includeStats: true,
            includeStandup: true);

        Assert.Contains("## 站会视图", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("## 概览", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("## 时间线", rendered, StringComparison.Ordinal);
        Assert.Contains("昨天完成", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void StandupTemplate_WithoutStandupSection_DerivesFromDailyStats()
    {
        var stats = new[]
        {
            new DailyActivityStat(
                new DateOnly(2026, 12, 8),
                20,
                120,
                new Dictionary<string, int>(StringComparer.Ordinal) { ["Rider"] = 12 }),
            new DailyActivityStat(
                new DateOnly(2026, 12, 9),
                12,
                60,
                new Dictionary<string, int>(StringComparer.Ordinal) { ["Chrome"] = 8 })
        };

        var rendered = ReportPresentationRenderer.Render(
            "# 区间报告\n\n## 总结\n统计内容。",
            ReportTemplateKind.Standup,
            includeSummary: true,
            includeTimeline: true,
            includeStats: true,
            includeStandup: true,
            stats);

        Assert.Contains("## 站会视图", rendered, StringComparison.Ordinal);
        Assert.Contains("昨天完成", rendered, StringComparison.Ordinal);
        Assert.Contains("今天计划", rendered, StringComparison.Ordinal);
        Assert.Contains("区间共 32 条活动", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void StandupTemplate_WithoutStandupSection_ReturnsAnExplicitEmptyState()
    {
        var rendered = ReportPresentationRenderer.Render(
            "# 区间报告\n\n## 总结\n没有站会内容。",
            ReportTemplateKind.Standup,
            includeSummary: true,
            includeTimeline: true,
            includeStats: true,
            includeStandup: true);

        Assert.Contains("该版本没有站会内容", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("## 总结", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void TeamUpdateAudience_KeepsSummaryAndActions_HidesInternalSections()
    {
        var rendered = ReportPresentationRenderer.Render(
            FullMarkdown,
            ReportTemplateKind.Daily,
            includeSummary: true,
            includeTimeline: true,
            includeStats: true,
            includeStandup: true,
            dailyStats: null,
            ReportAudience.TeamUpdate);

        Assert.Contains("## 概览", rendered, StringComparison.Ordinal);
        Assert.Contains("## 关键成果", rendered, StringComparison.Ordinal);
        Assert.Contains("## 项目进展", rendered, StringComparison.Ordinal);
        Assert.Contains("## 下一步", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("## 时间线", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("## 每日统计", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("## 站会视图", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("## 证据", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void ClientProgressAudience_AlsoHidesHighlightsButKeepsProjectsAndActions()
    {
        var rendered = ReportPresentationRenderer.Render(
            FullMarkdown,
            ReportTemplateKind.Daily,
            includeSummary: true,
            includeTimeline: true,
            includeStats: true,
            includeStandup: true,
            dailyStats: null,
            ReportAudience.ClientProgress);

        Assert.Contains("## 概览", rendered, StringComparison.Ordinal);
        Assert.Contains("## 项目进展", rendered, StringComparison.Ordinal);
        Assert.Contains("## 下一步", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("## 关键成果", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("## 时间线", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("## 证据", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void TeamAudience_HidesCategoryStatsTable()
    {
        const string markdown = """
            # 区间报告

            ## 总结
            本期完成迁移。

            ## 应用分类
            | 类别 | 事件数 |
            |---|---|
            | 开发 | 20 |
            """;

        var rendered = ReportPresentationRenderer.Render(
            markdown,
            ReportTemplateKind.Weekly,
            includeSummary: true,
            includeTimeline: true,
            includeStats: true,
            includeStandup: true,
            audience: ReportAudience.TeamUpdate);

        Assert.Contains("## 总结", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("## 应用分类", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void StandupTemplate_ClientAudienceDoesNotLeakTheStandupView()
    {
        var rendered = ReportPresentationRenderer.Render(
            Markdown,
            ReportTemplateKind.Standup,
            includeSummary: true,
            includeTimeline: true,
            includeStats: true,
            includeStandup: true,
            audience: ReportAudience.ClientProgress);

        Assert.DoesNotContain("## 站会视图", rendered, StringComparison.Ordinal);
        Assert.Contains("## 概览", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void StandupTemplate_PersonalAudienceKeepsTheFastPath()
    {
        var rendered = ReportPresentationRenderer.Render(
            Markdown,
            ReportTemplateKind.Standup,
            includeSummary: true,
            includeTimeline: true,
            includeStats: true,
            includeStandup: true,
            audience: ReportAudience.PersonalReview);

        Assert.Contains("## 站会视图", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("## 概览", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void PersonalReviewAudience_IsTheExistingCanonicalOutput()
    {
        var rendered = ReportPresentationRenderer.Render(
            Markdown,
            ReportTemplateKind.Daily,
            includeSummary: true,
            includeTimeline: true,
            includeStats: true,
            includeStandup: true,
            dailyStats: null,
            ReportAudience.PersonalReview);

        Assert.Equal(Markdown, rendered);
    }

    private const string FullMarkdown = """
        # 2026年12月09日 活动日报

        ## 概览
        完成了迁移方案。

        ## 关键成果
        - 完成迁移

        ## 项目进展
        | 项目 | 进展 |
        |---|---|
        | 迁移 | 完成 |

        ## 下一步
        - 评审

        ## 时间线
        - `09:00` Rider

        ## 每日统计
        | 日期 | 事件数 |
        |---|---|
        | 2026-12-09 | 12 |

        ## 站会视图
        - **昨天完成**：迁移方案

        ## 证据
        - [E1] 09:00 Rider
        """;
}
