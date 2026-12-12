namespace AiAssistant.Desktop.Dialogs;

/// <summary>
/// Modal confirmation surface. Production attaches the service to the main window; tests substitute
/// a fake so view-model commands can assert the request without opening a window.
/// </summary>
public interface IDialogService
{
    Task<bool> ConfirmAsync(DialogConfirmRequest request, CancellationToken ct = default);

    /// <summary>Asks for text; returns null when the user cancels.</summary>
    Task<string?> PromptAsync(DialogPromptRequest request, CancellationToken ct = default);
}
