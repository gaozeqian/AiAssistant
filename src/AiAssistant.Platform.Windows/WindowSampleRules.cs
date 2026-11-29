namespace AiAssistant.Platform.Windows;

/// <summary>
/// Pure rules for turning a raw Win32 foreground window into a capture sample. Extracted from
/// <see cref="WindowsWindowActivitySource"/> so the fallback behaviour is testable without a desktop:
/// an empty title falls back to the process name, and a window with neither is not recorded at all.
/// </summary>
internal static class WindowSampleRules
{
    internal const string UnknownAppName = "Unknown";

    /// <summary>
    /// Resolves the app/title pair for a foreground window. Returns null when there is nothing worth
    /// recording — a window whose title is blank and whose process cannot be identified.
    /// </summary>
    internal static (string AppName, string Title)? Resolve(string? rawTitle, string? resolvedAppName)
    {
        var title = rawTitle?.Trim() ?? string.Empty;
        var appName = string.IsNullOrWhiteSpace(resolvedAppName) ? UnknownAppName : resolvedAppName;

        if (title.Length == 0 && string.Equals(appName, UnknownAppName, StringComparison.Ordinal))
        {
            return null;
        }

        return (appName, title.Length == 0 ? appName : title);
    }
}

/// <summary>
/// Display naming for capture sources. "\\.\DISPLAY2" becomes "2" so the timeline reads 「显示器 2」
/// instead of the raw device path.
/// </summary>
internal static class DisplayNaming
{
    internal static string FriendlyName(string deviceName)
    {
        if (string.IsNullOrEmpty(deviceName))
        {
            return deviceName;
        }

        var digits = new string(deviceName.Where(char.IsDigit).ToArray());
        return digits.Length == 0 ? deviceName : digits;
    }
}
