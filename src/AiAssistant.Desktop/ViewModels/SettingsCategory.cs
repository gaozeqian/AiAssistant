namespace AiAssistant.Desktop.ViewModels;

/// <summary>
/// Categories in the independent settings window. Values are persisted in <c>ui-state.json</c>;
/// append new members instead of reordering existing ones.
/// </summary>
public enum SettingsCategory
{
    General,
    Capture,
    Voice,
    Reports,
    Model,
    Projects,
    Calendar,
    Mcp,
    Data,
    Privacy,
}
