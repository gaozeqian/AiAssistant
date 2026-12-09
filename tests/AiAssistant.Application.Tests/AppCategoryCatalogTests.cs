using AiAssistant.Application.Ports;

namespace AiAssistant.Application.Tests;

[Trait("Category", "Unit")]
public sealed class AppCategoryCatalogTests
{
    [Fact]
    public void DefaultRules_CategorizeCommonApps_AtLeastSixtyPercent()
    {
        var catalog = new AppCategoryCatalog();
        string[] apps =
        [
            "Rider",
            "Google Chrome",
            "Slack",
            "Notion",
            "Zoom",
            "Finder",
            "AnUnmappedInternalTool",
            "AnotherUnmappedTool",
            "UnknownApp",
            "MysteryApp"
        ];

        var categorized = apps.Count(app => catalog.Resolve(app) != ActivityCategory.Uncategorized);

        Assert.True(categorized / (double)apps.Length >= 0.6);
        Assert.Equal(ActivityCategory.Development, catalog.Resolve("Rider"));
        Assert.Equal(ActivityCategory.Browsing, catalog.Resolve("Google Chrome"));
        Assert.Equal(ActivityCategory.Meetings, catalog.Resolve("Zoom"));
        Assert.Equal(ActivityCategory.Uncategorized, catalog.Resolve("AnUnmappedInternalTool"));
    }

    [Fact]
    public void ChineseLabels_RoundTripThroughStorageValues()
    {
        Assert.True(ActivityCategoryText.TryParse("开发", out var development));
        Assert.Equal(ActivityCategory.Development, development);
        Assert.Equal("开发", ActivityCategoryText.Label(development));
        Assert.Equal("Development", ActivityCategoryText.ToStorageValue(development));
    }
}
