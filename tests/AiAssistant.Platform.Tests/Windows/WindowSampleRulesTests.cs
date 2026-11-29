using AiAssistant.Platform.Windows;

namespace AiAssistant.Platform.Tests.Windows;

/// <summary>
/// The foreground-window rules decide what reaches the timeline. They were inline in
/// <see cref="WindowsWindowActivitySource"/> and therefore only exercised on a real desktop; these
/// cases pin the three branches the capture loop depends on.
/// </summary>
[Trait("Category", "Unit")]
[Trait("OS", "Windows")]
public sealed class WindowSampleRulesTests
{
    [Fact]
    public void Resolve_TitleAndApp_KeepsBoth()
    {
        var resolved = WindowSampleRules.Resolve("Main.cs - Rider", "rider64");

        Assert.NotNull(resolved);
        Assert.Equal("rider64", resolved!.Value.AppName);
        Assert.Equal("Main.cs - Rider", resolved.Value.Title);
    }

    [Fact]
    public void Resolve_BlankTitle_FallsBackToAppName()
    {
        var resolved = WindowSampleRules.Resolve("   ", "explorer");

        Assert.NotNull(resolved);
        Assert.Equal("explorer", resolved!.Value.Title);
        Assert.Equal("explorer", resolved.Value.AppName);
    }

    [Fact]
    public void Resolve_UnknownAppWithTitle_KeepsTitle()
    {
        var resolved = WindowSampleRules.Resolve("系统设置", null);

        Assert.NotNull(resolved);
        Assert.Equal(WindowSampleRules.UnknownAppName, resolved!.Value.AppName);
        Assert.Equal("系统设置", resolved.Value.Title);
    }

    [Fact]
    public void Resolve_NothingUseful_ReturnsNull()
    {
        Assert.Null(WindowSampleRules.Resolve(null, null));
        Assert.Null(WindowSampleRules.Resolve("", ""));
        Assert.Null(WindowSampleRules.Resolve("   ", WindowSampleRules.UnknownAppName));
    }

    [Fact]
    public void Resolve_TrimsTitle()
    {
        var resolved = WindowSampleRules.Resolve("  padded title  ", "app");

        Assert.NotNull(resolved);
        Assert.Equal("padded title", resolved!.Value.Title);
    }

    [Theory]
    [InlineData(@"\\.\DISPLAY2", "2")]
    [InlineData(@"\\.\DISPLAY1", "1")]
    [InlineData(@"\\.\DISPLAY12", "12")]
    [InlineData("DISPLAY", "DISPLAY")]
    [InlineData("Built-in Retina", "Built-in Retina")]
    [InlineData("", "")]
    public void FriendlyName_ExtractsDisplayDigits(string deviceName, string expected)
    {
        Assert.Equal(expected, DisplayNaming.FriendlyName(deviceName));
    }
}
