using Avalonia.Controls;

namespace AiAssistant.Desktop.Views.Diagnostics;

public sealed partial class DiagnosticsView : UserControl
{
    public DiagnosticsView()
    {
        InitializeComponent();
    }

    /// <summary>Test/E2E helper; users switch tabs through the TabControl itself.</summary>
    public void SelectTab(int index) => DiagnosticsTabs.SelectedIndex = index;

    /// <summary>Persisted by the window so diagnostics reopen on the last tab.</summary>
    public int SelectedTabIndex
    {
        get => DiagnosticsTabs.SelectedIndex;
        set => DiagnosticsTabs.SelectedIndex = Math.Clamp(value, 0, Math.Max(0, DiagnosticsTabs.ItemCount - 1));
    }
}
