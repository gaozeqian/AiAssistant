namespace AiAssistant.Platform.Windows.Accessibility;

/// <summary>
/// Window-class knowledge the accessibility path depends on. Chromium (Chrome, Edge, Brave and every
/// Electron app: VS Code, Slack, Teams, Discord) and Firefox paint page content with a compositor, so
/// their only meaningful child HWND is a render host that answers nothing to WM_GETTEXT — the text lives
/// in the UI Automation tree only. WinUI/UWP apps hide behind <c>ApplicationFrameWindow</c>, which is
/// the same situation: the frame owns no real edit control.
/// </summary>
internal static class WindowsWindowClasses
{
    private const int MaxClassNameLength = 256;

    internal static string? GetClassName(nint windowHandle)
    {
        if (!OperatingSystem.IsWindows() || windowHandle == 0)
        {
            return null;
        }

        var buffer = new char[MaxClassNameLength];
        var length = Win32Native.GetClassNameW(windowHandle, buffer, buffer.Length);
        return length > 0 ? new string(buffer, 0, length) : null;
    }

    internal static bool IsCompositedRenderer(string? className) => className switch
    {
        "Chrome_WidgetWin_0" or "Chrome_WidgetWin_1" => true,
        "MozillaWindowClass" => true,
        "ApplicationFrameWindow" => true,
        _ => false
    };
}
