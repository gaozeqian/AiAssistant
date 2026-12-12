using Avalonia.Controls;
using Avalonia.Threading;

namespace AiAssistant.Desktop.Dialogs;

/// <summary>
/// Creates <see cref="DialogWindow"/> instances owned by the main window. One instance is attached by
/// <c>ShellApp</c>; view models receive it through <see cref="ViewModels.ShellViewModel.DialogService"/>.
/// </summary>
public sealed class DialogService : IDialogService
{
    private Window? _owner;

    /// <summary>Sets the window that owns future dialogs; called once the shell window exists.</summary>
    public void Attach(Window owner) => _owner = owner;

    public async Task<bool> ConfirmAsync(DialogConfirmRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var owner = _owner;
        if (owner is null || !owner.IsVisible)
        {
            return request.DefaultConfirm;
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            // View-model commands run on the UI thread; a background caller must not block on a
            // dialog it cannot own. Return the safe default instead.
            return request.DefaultConfirm;
        }

        var dialog = new DialogWindow { DataContext = request };
        try
        {
            return await dialog.ShowDialog<bool>(owner).ConfigureAwait(true);
        }
        catch (InvalidOperationException)
        {
            // The owner can close while the dialog is opening (quit from another window). Treat it
            // as a cancel rather than crashing the exit path.
            return false;
        }
    }

    public async Task<string?> PromptAsync(DialogPromptRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var owner = _owner;
        if (owner is null || !owner.IsVisible)
        {
            return null;
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            return null;
        }

        var dialog = new PromptDialogWindow
        {
            DataContext = new PromptDialogViewModel(request),
        };
        try
        {
            return await dialog.ShowDialog<string?>(owner).ConfigureAwait(true);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
