using System.Text.Json;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using AiAssistant.LocalApi;

namespace AiAssistant.LocalApi.Tests;

/// <summary>
/// 评审项 [4]：模型全程不可用时，MCP 侧必须能看出这一版报告只有统计证据。
/// 之前 list_reports / get_report 只回模型名与档位，"extractive" 看起来和正常版本没有区别。
/// </summary>
[Trait("Category", "Unit")]
public sealed class McpReportSummaryStatusTests
{
    private static readonly DateOnly Date = new(2026, 11, 20);

    [Fact]
    public async Task GetReport_SurfacesDegradedSummaryStatus()
    {
        var catalog = await CreateCatalogAsync(ReportSummaryStatus.Retryable(new DateTimeOffset(2026, 11, 20, 9, 0, 0, TimeSpan.Zero)));

        var result = await catalog.InvokeAsync(McpToolCatalog.GetReport, Arguments("""{"date":"2026-11-20"}"""), CancellationToken.None);

        Assert.False(result.IsError);
        using var payload = JsonDocument.Parse(result.Text);
        Assert.True(payload.RootElement.GetProperty("degraded").GetBoolean());
        Assert.Equal("degraded", payload.RootElement.GetProperty("summaryStatus").GetString());
        Assert.Equal("extractive", payload.RootElement.GetProperty("modelId").GetString());
    }

    [Fact]
    public async Task ListReports_MarksDegradedVersionInMetadata()
    {
        var catalog = await CreateCatalogAsync(ReportSummaryStatus.Retryable(new DateTimeOffset(2026, 11, 20, 9, 0, 0, TimeSpan.Zero)));

        var result = await catalog.InvokeAsync(McpToolCatalog.ListReports, Arguments("""{"date":"2026-11-20"}"""), CancellationToken.None);

        Assert.False(result.IsError);
        using var payload = JsonDocument.Parse(result.Text);
        var version = Assert.Single(payload.RootElement.GetProperty("versions").EnumerateArray());
        Assert.True(version.GetProperty("degraded").GetBoolean());
        Assert.Equal("degraded", version.GetProperty("summaryStatus").GetString());
    }

    [Fact]
    public async Task GetReport_HealthyVersionIsNotMarkedDegraded()
    {
        var catalog = await CreateCatalogAsync(ReportSummaryStatus.Complete);

        var result = await catalog.InvokeAsync(McpToolCatalog.GetReport, Arguments("""{"date":"2026-11-20"}"""), CancellationToken.None);

        Assert.False(result.IsError);
        using var payload = JsonDocument.Parse(result.Text);
        Assert.False(payload.RootElement.GetProperty("degraded").GetBoolean());
        Assert.Equal("generated", payload.RootElement.GetProperty("summaryStatus").GetString());
    }

    private static async Task<McpToolCatalog> CreateCatalogAsync(ReportSummaryStatus status)
    {
        var reports = new InMemoryReportRepository();
        var statsJson = JsonSerializer.Serialize(new
        {
            Standup = new { Yesterday = "", Today = "", Blockers = Array.Empty<string>() },
            SummaryStatus = status
        });
        await reports.AppendAsync(
            Date,
            "# 2026-11-20 活动日报\n\n## 概览\n模型摘要未能生成或验证，以下保留已入库的统计和时段证据。",
            statsJson,
            "extractive",
            ModelEndpointTier.LocalOffline,
            false,
            ReportTriggerSource.ScheduledDaily,
            new DateTimeOffset(2026, 11, 20, 9, 0, 0, TimeSpan.Zero),
            CancellationToken.None);
        return new McpToolCatalog(new QueryableEventRepository([]), reports, new SystemClock());
    }

    private static JsonElement Arguments(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
