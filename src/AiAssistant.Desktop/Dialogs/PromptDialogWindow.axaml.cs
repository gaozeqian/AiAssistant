using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;

namespace AiAssistant.Desktop.Dialogs;

/// <summary>
/// Text-input dialog used by destructive data actions. Returns the entered text or null when the
/// user cancels; validation (required acknowledgement / non-empty) is enforced before Close.
/// </summary>
public sealed partial class PromptDialogWindow : Window
{
    public PromptDialogWindow()
    {
        InitializeComponent();
        Opened += (_, _) =>
        {
            InputBox.Focus();
            InputBox.SelectAll();
        };
    }

    private PromptDialogViewModel? ViewModel => DataContext as PromptDialogViewModel;

    private void OnConfirm(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { CanConfirm: true } viewModel)
        {
            Close(viewModel.Input);
        }
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);

    private async void OnCopy(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(InputBox.Text) || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
        {
            return;
        }

        try
        {
            await clipboard.SetTextAsync(InputBox.Text);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            // Clipboard providers may be unavailable in headless/remote sessions; the text stays selectable.
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                "Desktop.PromptDialogWindow.Copy",
                ex);
        }
    }
}
