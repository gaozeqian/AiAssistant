using Avalonia.Controls;
using Avalonia.Input;
using AiAssistant.Desktop.ViewModels;

namespace AiAssistant.Desktop.Views.Tabs;

public sealed partial class SearchTabView : TabViewBase
{
    public SearchTabView()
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
