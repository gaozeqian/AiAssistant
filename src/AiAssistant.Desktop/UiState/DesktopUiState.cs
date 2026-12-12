namespace AiAssistant.Desktop.UiState;

/// <summary>
/// Desktop-only state that is not a domain preference: window geometry, the page the user left open,
/// and whether the next launch should surface the window. Stored beside the encrypted data directory
/// but never inside the database; it contains no user content.
/// </summary>
public sealed record DesktopUiState(
    WindowPlacement? MainWindow = null,
    int LastSectionIndex = 0,
    bool SidebarCollapsed = false,
    bool ShowMainWindowOnStart = false,
    Dictionary<string, double>? SplitterWidths = null,
    WindowPlacement? SettingsWindow = null,
    WindowPlacement? DiagnosticsWindow = null,
    int? LastSettingsCategory = null,
    int LastDiagnosticsTab = 0);
