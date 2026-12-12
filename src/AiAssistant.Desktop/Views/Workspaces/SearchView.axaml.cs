using AiAssistant.Desktop.ViewModels;
using Avalonia.Controls;
using Avalonia.Input;

namespace AiAssistant.Desktop.Views.Workspaces;

public sealed partial class SearchView : DesktopViewBase
{
    public SearchView()
    {
        InitializeComponent();
    }

    protected override void OnCompactChanged(bool compact) =>
        LayoutGrid.ColumnDefinitions[0].Width = SidebarWidth(compact);

    /// <summary>Called by the shell after Ctrl+F so the user can type without clicking first.</summary>
    public void FocusQuery() => QueryBox.Focus();

    /// <summary>Enter runs the same command as 「检索证据」; otherwise the query needs a mouse trip.</summary>
    private void OnQueryKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox { DataContext: SearchViewModel search })
        {
            return;
        }

        if (search.SearchCommand.CanExecute(null))
        {
            search.SearchCommand.Execute(null);
            e.Handled = true;
        }
    }
}
