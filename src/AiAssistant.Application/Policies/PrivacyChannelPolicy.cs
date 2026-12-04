namespace AiAssistant.Application.Policies;

/// <summary>
/// Precedence rules for the two opt-in evidence channels. An explicitly set environment variable wins
/// (headless runs and enterprise pinning), otherwise the value saved from the 「隐私与控制」 page, and
/// otherwise the documented default. Only strings are parsed here so the rule stays testable without
/// mutating process state.
/// </summary>
public static class PrivacyChannelPolicy
{
    /// <summary>Environment, then persisted UI choice, then the built-in default.</summary>
    public static bool Resolve(bool? environmentValue, bool? persistedValue, bool defaultValue) =>
        environmentValue ?? persistedValue ?? defaultValue;

    /// <summary>Only the literal <c>true</c> opts into microphone transcription; any other value pins it off.</summary>
    public static bool? ParseMeetingTranscription(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return string.Equals(raw.Trim(), "true", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Only the literal <c>false</c> disables the tab route; any other value pins it on.</summary>
    public static bool? ParseBrowserTabIngest(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return !string.Equals(raw.Trim(), "false", StringComparison.OrdinalIgnoreCase);
    }
}
