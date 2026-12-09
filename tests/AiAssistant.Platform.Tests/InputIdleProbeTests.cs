using AiAssistant.Platform.Linux;
using AiAssistant.Platform.Linux.Desktop;
using AiAssistant.Platform.macOS;

namespace AiAssistant.Platform.Tests;

[Trait("Category", "Unit")]
public sealed class InputIdleProbeTests
{
    [Fact]
    public void MacIdleProbe_OnOtherPlatforms_ReturnsNull()
    {
        if (OperatingSystem.IsMacOS())
        {
            Assert.Skip("CoreGraphics idle probe needs a real macOS session; covered by manual acceptance.");
        }

        Assert.Null(new MacInputIdleProbe().GetIdleDuration());
    }

    [Fact]
    public void LinuxIdleProbe_OnOtherPlatforms_ReturnsNull()
    {
        if (OperatingSystem.IsLinux())
        {
            Assert.Skip("XScreenSaver idle probe needs a real X11 session; covered by manual acceptance.");
        }

        Assert.Null(new LinuxInputIdleProbe(new LinuxDisplayBackendState()).GetIdleDuration());
    }
}
