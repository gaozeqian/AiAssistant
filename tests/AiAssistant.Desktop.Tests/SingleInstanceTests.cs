using AiAssistant.Desktop;
using AiAssistant.Testing.Common;

namespace AiAssistant.Desktop.Tests;

/// <summary>
/// The single-instance claim is the only thing that prevents a second recorder from opening the same
/// encrypted database. It must be an atomic, cross-process authority on every platform: Windows uses a
/// named mutex, Linux/macOS an exclusive lock on a sidecar file. A "probe the activation socket" check
/// is not sufficient, because the socket only exists after the first instance finishes shell startup.
/// </summary>
[Trait("Category", "Unit")]
public sealed class SingleInstanceTests
{
    [Fact]
    public void TryBecomePrimary_SecondClaimForSameDataDirectory_IsRejected()
    {
        var root = TempArtifactDirectory.CreatePath("single-instance");
        Directory.CreateDirectory(root);
        var socketPath = Path.Combine(root, "instance.sock");

        Assert.True(SingleInstance.TryBecomePrimary(socketPath));
        Assert.False(SingleInstance.TryBecomePrimary(socketPath));
    }

    [Fact]
    public void TryBecomePrimary_DifferentDataDirectories_AreIndependent()
    {
        var first = TempArtifactDirectory.CreatePath("single-instance-a");
        var second = TempArtifactDirectory.CreatePath("single-instance-b");
        Directory.CreateDirectory(first);
        Directory.CreateDirectory(second);

        Assert.True(SingleInstance.TryBecomePrimary(Path.Combine(first, "instance.sock")));
        Assert.True(SingleInstance.TryBecomePrimary(Path.Combine(second, "instance.sock")));
    }

    [Fact]
    public async Task TryActivateExisting_NoListener_ReturnsFalseWithinBudget()
    {
        var root = TempArtifactDirectory.CreatePath("single-instance-idle");
        Directory.CreateDirectory(root);
        var socketPath = Path.Combine(root, "instance.sock");

        // Nothing is listening: the retry loop must give up instead of blocking forever.
        var activated = await SingleInstance.TryActivateExistingAsync(socketPath, TestContext.Current.CancellationToken);

        Assert.False(activated);
    }
}
