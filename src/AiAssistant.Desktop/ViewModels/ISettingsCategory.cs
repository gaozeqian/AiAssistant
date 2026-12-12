namespace AiAssistant.Desktop.ViewModels;

/// <summary>
/// One category in the settings window. View models own their save/discard semantics; the window owns
/// navigation, the dirty prompt and the restart prompt.
/// </summary>
public interface ISettingsCategory
{
    SettingsCategory Key { get; }

    string Title { get; }

    string Group { get; }

    string Description { get; }

    /// <summary>The view model the category view is typed against.</summary>
    object ViewModel { get; }

    /// <summary>True when the category has edits that a close/category switch would discard.</summary>
    bool HasUnsavedChanges { get; }

    /// <summary>True when a saved change only takes effect after a restart.</summary>
    bool RestartRequired { get; }

    Task SaveAsync(CancellationToken ct = default);

    Task DiscardAsync(CancellationToken ct = default);
}
