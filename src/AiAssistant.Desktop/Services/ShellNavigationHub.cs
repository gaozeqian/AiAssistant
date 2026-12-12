namespace AiAssistant.Desktop.Services;

/// <summary>
/// Navigation requests raised by workspace view models. The shell subscribes; the view models never
/// cast their parent DataContext to <c>ShellViewModel</c> just to switch a page.
/// </summary>
public sealed class ShellNavigationHub
{
    public event Action<ViewModels.WorkspaceKind>? WorkspaceRequested;

    public event Action<ViewModels.SettingsCategory>? SettingsRequested;

    public event Action? DiagnosticsRequested;

    public event Action? ShortcutsRequested;

    public event Action? QuitRequested;

    public void RequestWorkspace(ViewModels.WorkspaceKind kind) => WorkspaceRequested?.Invoke(kind);

    public void RequestSettings(ViewModels.SettingsCategory category = ViewModels.SettingsCategory.General) =>
        SettingsRequested?.Invoke(category);

    public void RequestDiagnostics() => DiagnosticsRequested?.Invoke();

    public void RequestShortcuts() => ShortcutsRequested?.Invoke();

    public void RequestQuit() => QuitRequested?.Invoke();
}
