namespace AiAssistant.Desktop.ViewModels;

/// <summary>
/// Implemented by pages that keep an explicit "save" button instead of applying every edit
/// immediately. The shell asks the outgoing page before switching tabs so a half-typed whitelist or
/// retention value cannot be dropped without the user noticing.
/// </summary>
public interface IUnsavedChangesSource
{
    /// <summary>True when the editable fields differ from the last loaded/saved values.</summary>
    bool HasUnsavedChanges { get; }
}
