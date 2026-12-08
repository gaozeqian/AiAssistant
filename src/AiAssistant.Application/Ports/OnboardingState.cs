namespace AiAssistant.Application.Ports;

/// <summary>
/// First-run progress. The value records the last completed step so a restart resumes where the
/// user left off; <see cref="Skipped"/> starts capture with the defaults and keeps the incomplete hint.
/// </summary>
public enum OnboardingState
{
    NotStarted,
    Permissions,
    Model,
    Privacy,
    Done,
    Skipped
}

public static class OnboardingStateExtensions
{
    /// <summary>Capture must wait until the privacy step has been shown and accepted or skipped.</summary>
    public static bool DelaysCapture(this OnboardingState state) =>
        state is OnboardingState.NotStarted or OnboardingState.Permissions or OnboardingState.Model;

    public static bool IsIncomplete(this OnboardingState state) =>
        state is not (OnboardingState.Done or OnboardingState.Skipped);
}
