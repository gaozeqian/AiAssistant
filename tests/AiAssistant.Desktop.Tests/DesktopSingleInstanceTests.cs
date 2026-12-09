using AiAssistant.Desktop;
using AiAssistant.Testing.Common;

namespace AiAssistant.Desktop.Tests;

[Trait("Category", "Unit")]
public sealed class DesktopSingleInstanceTests
{
    [Fact]
    public async Task Activation_ReachesRunningInstance()
    {
        using var directory = new TempArtifactDirectory("single-instance");
        var socketPath = directory.Combine("instance.sock");
        using var instance = new SingleInstance(socketPath);
        var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        instance.Start(() => activated.TrySetResult());
        Assert.True(instance.IsActive);
        Assert.True(SingleInstance.TryActivateExisting(socketPath));
        await activated.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Activation_CarriesShowReportsToken()
    {
        using var directory = new TempArtifactDirectory("single-instance");
        var socketPath = directory.Combine("instance.sock");
        using var instance = new SingleInstance(socketPath);
        var activated = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        instance.Start(message => activated.TrySetResult(message));
        Assert.True(instance.IsActive);
        Assert.True(SingleInstance.TryActivateExisting(socketPath, showReports: true));

        Assert.Equal("show-reports", await activated.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void ActivationWithoutListener_ReturnsFalse()
    {
        using var directory = new TempArtifactDirectory("single-instance");

        Assert.False(SingleInstance.TryActivateExisting(directory.Combine("missing.sock")));
    }
}
