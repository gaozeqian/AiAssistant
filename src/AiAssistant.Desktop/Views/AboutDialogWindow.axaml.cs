using Avalonia.Controls;
using Avalonia.Interactivity;

namespace AiAssistant.Desktop.Views;

/// <summary>Non-resizable about box: version, local data location, diagnostics and legal notices.</summary>
public sealed partial class AboutDialogWindow : Window
{
    public AboutDialogWindow()
    {
        InitializeComponent();
        KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        };
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
