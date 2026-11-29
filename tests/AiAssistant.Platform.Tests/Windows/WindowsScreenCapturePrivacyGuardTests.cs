using AiAssistant.Application.Policies;
using AiAssistant.Platform.Windows;
using CopyResult = AiAssistant.Platform.Windows.WindowsScreenCapturePrivacyGuard.CopyResult;

namespace AiAssistant.Platform.Tests;

[Trait("Category", "Unit")]
public sealed class WindowsScreenCapturePrivacyGuardTests
{
    [Theory]
    [InlineData("secret-editor", "工作区", "secret-editor")]
    [InlineData("Editor", "客户项目 - 私密", "客户项目")]
    [InlineData("Browser", "INCognito", null)]
    public void ExcludedBackgroundWindow_BlocksCopyForTheWholeDesktop(string appName, string title, string? customPattern)
    {
        var policy = new PrivacyBlacklistPolicy();
        if (customPattern is not null)
        {
            policy.UpdateCustomPatterns([customPattern]);
        }

        var guard = new WindowsScreenCapturePrivacyGuard(policy, inspect =>
            inspect("AllowedForeground", "工作区") && inspect(appName, title));

        Assert.Equal(CopyResult.Blocked, guard.TryCopyPixels(UnexpectedCopy, CancellationToken.None));
    }

    [Theory]
    [InlineData(null, "普通标题")]
    [InlineData("Editor", null)]
    public void UnresolvedVisibleWindowIdentity_BlocksCopy(string? appName, string? title)
    {
        var guard = new WindowsScreenCapturePrivacyGuard(new PrivacyBlacklistPolicy(), inspect => inspect(appName, title));

        Assert.Equal(CopyResult.Blocked, guard.TryCopyPixels(UnexpectedCopy, CancellationToken.None));
    }

    [Fact]
    public void FailedEnumeration_BlocksCopyEvenWhenObservedWindowsAreAllowed()
    {
        var guard = new WindowsScreenCapturePrivacyGuard(new PrivacyBlacklistPolicy(), inspect =>
        {
            Assert.True(inspect("Editor", "工作区"));
            return false;
        });

        Assert.Equal(CopyResult.Blocked, guard.TryCopyPixels(UnexpectedCopy, CancellationToken.None));
    }

    [Fact]
    public void AllowedWindowWithEmptyTitle_CopiesUntilSharedPolicyChanges()
    {
        var policy = new PrivacyBlacklistPolicy();
        var guard = new WindowsScreenCapturePrivacyGuard(policy, inspect => inspect("SampleEditor", string.Empty));

        Assert.Equal(CopyResult.Copied, guard.TryCopyPixels(() => true, CancellationToken.None));
        policy.UpdateCustomPatterns(["sampleeditor"]);
        Assert.Equal(CopyResult.Blocked, guard.TryCopyPixels(UnexpectedCopy, CancellationToken.None));
        policy.UpdateCustomPatterns([]);
        Assert.Equal(CopyResult.Copied, guard.TryCopyPixels(() => true, CancellationToken.None));
    }

    [Fact]
    public void ExcludedWindowDetectedAfterCopy_DiscardsPixels()
    {
        var appeared = false;
        var guard = new WindowsScreenCapturePrivacyGuard(new PrivacyBlacklistPolicy(), inspect =>
            inspect("Editor", "工作区") && (!appeared || inspect("Keepass", "")));

        var result = guard.TryCopyPixels(() => appeared = true, CancellationToken.None);

        Assert.True(appeared);
        Assert.Equal(CopyResult.Blocked, result);
    }

    [Fact]
    public void CopyFailureWithAllowedWindows_IsNotTreatedAsPrivacyBlock()
    {
        var guard = new WindowsScreenCapturePrivacyGuard(new PrivacyBlacklistPolicy(), inspect => inspect("Editor", "工作区"));

        Assert.Equal(CopyResult.Failed, guard.TryCopyPixels(() => false, CancellationToken.None));
    }

    private static bool UnexpectedCopy() => throw new InvalidOperationException("隐私检查未通过时不得复制像素。");
}
