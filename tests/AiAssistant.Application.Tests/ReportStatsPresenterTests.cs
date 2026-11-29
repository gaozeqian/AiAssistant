using AiAssistant.Application.UseCases;

namespace AiAssistant.Application.Tests;

/// <summary>
/// The standup block is read from the persisted <c>stats_json</c>, so its field names are a storage
/// contract. These cases pin the three behaviours the desktop panel relies on: normal content,
/// absent content, and malformed JSON (which must render differently from "no standup").
/// </summary>
[Trait("Category", "Unit")]
public sealed class ReportStatsPresenterTests
{
    [Fact]
    public void Format_RendersYesterdayTodayAndBlockers()
    {
        const string json = """
            {"Standup":{"Yesterday":"完成采集重试","Today":"接入 FTS","Blockers":["等待评审","缺真机"]}}
            """;

        var text = ReportStatsPresenter.Format(json);

        Assert.Contains("昨天：完成采集重试", text, StringComparison.Ordinal);
        Assert.Contains("今天：接入 FTS", text, StringComparison.Ordinal);
        Assert.Contains("阻塞：等待评审；缺真机", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Format_MissingStandup_SaysNoContent()
    {
        Assert.Equal("该版本没有站会内容", ReportStatsPresenter.Format("""{"Evidence":{"IsPreview":false}}"""));
        Assert.Equal("该版本没有站会内容", ReportStatsPresenter.Format("{}"));
        Assert.Equal("该版本没有站会内容", ReportStatsPresenter.Format(null));
    }

    [Fact]
    public void Format_EmptyFields_FallBackToPlaceholders()
    {
        const string json = """{"Standup":{"Yesterday":"","Today":"","Blockers":[]}}""";

        // 全空视为"没有站会内容"，而不是渲染三行占位符。
        Assert.Equal("该版本没有站会内容", ReportStatsPresenter.Format(json));
    }

    [Fact]
    public void Format_MalformedJson_IsDistinguishableFromMissingContent()
    {
        Assert.Equal("站会数据格式不可用", ReportStatsPresenter.Format("{not json"));
    }

    [Fact]
    public void Format_PropertyNamesAreCaseInsensitive()
    {
        const string json = """{"standup":{"yesterday":"a","today":"b","blockers":["c"]}}""";

        var text = ReportStatsPresenter.Format(json);

        Assert.Contains("昨天：a", text, StringComparison.Ordinal);
        Assert.Contains("阻塞：c", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadStandup_ReturnsTypedView()
    {
        var view = ReportStatsPresenter.ReadStandup("""{"Standup":{"Yesterday":"y","Today":"t","Blockers":["b1"]}}""");

        Assert.True(view.HasContent);
        Assert.Equal("y", view.Yesterday);
        Assert.Equal("t", view.Today);
        Assert.Equal(["b1"], view.Blockers);
    }
}
