using AiAssistant.Application.Policies;

namespace AiAssistant.Application.Tests;

[Trait("Category", "Unit")]
public sealed class ScreenCaptureCadencePolicyTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 4, 1, 0, 0, TimeSpan.Zero);

    private static ScreenCaptureCadenceOptions Options() => new()
    {
        Enabled = true,
        FallbackInterval = TimeSpan.FromSeconds(10),
        AccessibilityRefreshInterval = TimeSpan.FromSeconds(5),
        MinCaptureInterval = TimeSpan.FromSeconds(5),
        MaxCaptureInterval = TimeSpan.FromSeconds(90),
        IdleSuppressionThreshold = TimeSpan.FromSeconds(90)
    };

    [Fact]
    public void WindowSwitch_AlwaysCapturesEvenWhenAccessibilityIsFresh()
    {
        var policy = new ScreenCaptureCadencePolicy(Options());

        var decision = policy.Evaluate(new ScreenCaptureObservation(
            WindowChanged: true,
            AccessibilityAvailable: true,
            AccessibilityTextChanged: false,
            InputIdle: TimeSpan.Zero,
            NowUtc: Start));

        Assert.True(decision.CaptureFrame);
        Assert.Equal(ScreenCaptureTrigger.WindowSwitch, decision.Trigger);
    }

    [Fact]
    public void StableAccessibilityText_SuppressesFramesUntilMaxInterval()
    {
        var policy = new ScreenCaptureCadencePolicy(Options());
        policy.RecordCapture(Start);

        var atThirtySeconds = policy.Evaluate(new ScreenCaptureObservation(
            false, true, false, TimeSpan.Zero, Start.AddSeconds(30)));
        Assert.False(atThirtySeconds.CaptureFrame);
        Assert.Equal("accessibility-fresh", atThirtySeconds.Reason);

        var atNinetySeconds = policy.Evaluate(new ScreenCaptureObservation(
            false, true, false, TimeSpan.Zero, Start.AddSeconds(90)));
        Assert.True(atNinetySeconds.CaptureFrame);
        Assert.Equal(ScreenCaptureTrigger.MaxInterval, atNinetySeconds.Trigger);
    }

    [Fact]
    public void ContentChange_CapturesAfterDebounceWindow()
    {
        var policy = new ScreenCaptureCadencePolicy(Options());
        policy.RecordCapture(Start);

        var tooSoon = policy.Evaluate(new ScreenCaptureObservation(
            false, true, true, TimeSpan.Zero, Start.AddSeconds(2)));
        Assert.False(tooSoon.CaptureFrame);

        var afterDebounce = policy.Evaluate(new ScreenCaptureObservation(
            false, true, true, TimeSpan.Zero, Start.AddSeconds(6)));
        Assert.True(afterDebounce.CaptureFrame);
        Assert.Equal(ScreenCaptureTrigger.ContentChanged, afterDebounce.Trigger);
    }

    [Fact]
    public void MissingAccessibilityText_KeepsPeriodicFramesForOcr()
    {
        var policy = new ScreenCaptureCadencePolicy(Options());
        policy.RecordCapture(Start);

        var beforeFallback = policy.Evaluate(new ScreenCaptureObservation(
            false, false, false, TimeSpan.Zero, Start.AddSeconds(4)));
        Assert.False(beforeFallback.CaptureFrame);
        Assert.Equal("no-accessibility-wait", beforeFallback.Reason);

        var atFallback = policy.Evaluate(new ScreenCaptureObservation(
            false, false, false, TimeSpan.Zero, Start.AddSeconds(10)));
        Assert.True(atFallback.CaptureFrame);
        Assert.Equal(ScreenCaptureTrigger.PeriodicFallback, atFallback.Trigger);
    }

    [Fact]
    public void IdleInput_SuppressesFramesEvenAfterMaxInterval()
    {
        var policy = new ScreenCaptureCadencePolicy(Options());
        policy.RecordCapture(Start);

        var decision = policy.Evaluate(new ScreenCaptureObservation(
            WindowChanged: true,
            AccessibilityAvailable: true,
            AccessibilityTextChanged: true,
            InputIdle: TimeSpan.FromSeconds(120),
            NowUtc: Start.AddSeconds(300)));

        Assert.False(decision.CaptureFrame);
        Assert.Equal("input-idle", decision.Reason);
    }

    [Fact]
    public void DisabledCadence_AlwaysCaptures()
    {
        var policy = new ScreenCaptureCadencePolicy(new ScreenCaptureCadenceOptions { Enabled = false });

        var decision = policy.Evaluate(new ScreenCaptureObservation(
            false, true, false, TimeSpan.FromHours(1), Start));

        Assert.True(decision.CaptureFrame);
        Assert.Equal(ScreenCaptureTrigger.Always, decision.Trigger);
        Assert.Equal("always", decision.Trigger.ToMetadataValue());
    }

    [Theory]
    [InlineData(ScreenCaptureTrigger.WindowSwitch, "window-switch")]
    [InlineData(ScreenCaptureTrigger.ContentChanged, "content-changed")]
    [InlineData(ScreenCaptureTrigger.PeriodicFallback, "periodic-fallback")]
    [InlineData(ScreenCaptureTrigger.MaxInterval, "max-interval")]
    [InlineData(ScreenCaptureTrigger.Suppressed, "accessibility-fresh")]
    public void TriggerMetadata_IsStableKebabCase(ScreenCaptureTrigger trigger, string expected) =>
        Assert.Equal(expected, trigger.ToMetadataValue());
}
