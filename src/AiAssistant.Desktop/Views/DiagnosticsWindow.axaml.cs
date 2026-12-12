using Avalonia.Controls;
using Avalonia.Input;

namespace AiAssistant.Desktop.Views;

/// <summary>Independent diagnostics window; Esc closes it without touching the running app.</summary>
public sealed partial class DiagnosticsWindow : Window
{
    public DiagnosticsWindow()
    {
        InitializeComponent();
        KeyDown += OnKeyDown;
    }

    /// <summary>Last selected diagnostics tab; restored/saved through ui-state.json.</summary>
    public int SelectedTabIndex
    {
        get => DiagnosticsContent.SelectedTabIndex;
        set => DiagnosticsContent.SelectedTabIndex = value;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }

        e.Handled = true;
        Close();
    }
}
