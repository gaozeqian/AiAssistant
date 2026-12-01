using AiAssistant.Platform.Linux.X11;

namespace AiAssistant.Platform.Tests.Linux;

/// <summary>
/// Pure multi-monitor geometry: which output a point belongs to and which window is on top of it.
/// Runs without an X server so the privacy-relevant selection is covered on every CI platform.
/// </summary>
[Trait("Category", "Unit")]
public sealed class LinuxDisplayLayoutTests
{
    private static readonly X11Monitor Left = new("monitor-1", "1", -1920, 0, 1920, 1080, IsPrimary: false);
    private static readonly X11Monitor Primary = new("monitor-2", "2", 0, 0, 2560, 1440, IsPrimary: true);

    private static readonly IReadOnlyList<X11Monitor> Monitors = [Left, Primary];

    [Fact]
    public void MonitorAt_ResolvesTheOutputContainingThePoint_IncludingNegativeOrigins()
    {
        Assert.Same(Left, X11DisplayLayout.MonitorAt(Monitors, -1000, 500));
        Assert.Same(Primary, X11DisplayLayout.MonitorAt(Monitors, 1000, 500));
        // Boundary: the last pixel of the left output belongs to it, not to its neighbour.
        Assert.Same(Left, X11DisplayLayout.MonitorAt(Monitors, -1, 500));
        Assert.Same(Primary, X11DisplayLayout.MonitorAt(Monitors, 0, 0));
    }

    [Fact]
    public void MonitorAt_FallsBackToThePrimaryOutput_ForPointsOutsideEveryOutput()
    {
        Assert.Same(Primary, X11DisplayLayout.MonitorAt(Monitors, 999_999, 999_999));
        Assert.Null(X11DisplayLayout.MonitorAt([], 10, 10));
    }

    [Fact]
    public void TopWindowAt_ReturnsTheFrontMostWindow_ForBottomToTopStackingOrder()
    {
        var terminal = new X11WindowRef(1, 0, 0, 2560, 1440, "xterm", "Terminal");
        var browser = new X11WindowRef(2, 100, 100, 800, 600, "firefox", "Docs");
        IReadOnlyList<X11WindowRef> stacked = [terminal, browser];

        // Inside both windows: the later entry in stacking order is the one the user sees.
        var top = X11DisplayLayout.TopWindowAt(stacked, 200, 200);
        Assert.NotNull(top);
        Assert.Equal(browser.Window, top!.Window);
        Assert.Equal("firefox", top.AppName);

        // Outside the browser: the full-screen terminal is still on top there.
        var onlyTerminal = X11DisplayLayout.TopWindowAt(stacked, 2000, 1200);
        Assert.NotNull(onlyTerminal);
        Assert.Equal(terminal.Window, onlyTerminal!.Window);
    }

    [Fact]
    public void TopWindowAt_ReturnsNull_WhenTheMonitorShowsOnlyTheDesktop()
    {
        var narrow = new X11WindowRef(1, 0, 0, 100, 100, "xterm", "Terminal");
        Assert.Null(X11DisplayLayout.TopWindowAt([narrow], 1500, 800));
        Assert.Null(X11DisplayLayout.TopWindowAt([], 10, 10));
    }

    [Fact]
    public void WindowBounds_ExcludeTheExclusiveEdge()
    {
        var window = new X11WindowRef(1, 10, 10, 100, 50, "app", "title");
        Assert.True(window.Contains(10, 10));
        Assert.True(window.Contains(109, 59));
        Assert.False(window.Contains(110, 30));
        Assert.False(window.Contains(30, 60));
        Assert.False(window.Contains(9, 10));
    }
}
