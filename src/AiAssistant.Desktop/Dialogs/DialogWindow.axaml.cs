using Avalonia.Controls;
using Avalonia.Interactivity;

namespace AiAssistant.Desktop.Dialogs;

/// <summary>
/// Close-to-result modal window. The owner is disabled by <c>ShowDialog</c>; Tab stays inside the
/// two actions, Esc activates the cancel button and Enter activates the requested default.
/// </summary>
public sealed partial class DialogWindow : Window
{
    public DialogWindow()
    {
        InitializeComponent();
        Opened += OnOpened;
    }

    private void OnOpened(object? sender, EventArgs e)
    {
        if (DataContext is DialogConfirmRequest { DefaultConfirm: true })
        {
            ConfirmButton.Focus();
            return;
        }

        CancelButton.Focus();
    }

    private void OnConfirm(object? sender, RoutedEventArgs e) => Close(true);

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);
}
