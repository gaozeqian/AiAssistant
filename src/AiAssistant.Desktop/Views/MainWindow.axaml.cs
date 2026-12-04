using AiAssistant.Desktop.ViewModels;
using AiAssistant.Desktop.Views.Tabs;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AiAssistant.Desktop.Views;

public sealed partial class MainWindow : Window
{
    private ShellViewModel? _subscribedShell;

    public MainWindow()
    {
        InitializeComponent();
    }

    public void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_subscribedShell is not null)
        {
            _subscribedShell.SearchFocusRequested -= OnSearchFocusRequested;
        }

        _subscribedShell = DataContext as ShellViewModel;
        if (_subscribedShell is not null)
        {
            _subscribedShell.SearchFocusRequested += OnSearchFocusRequested;
        }
    }

    /// <summary>
    /// Ctrl+F switches to the search tab and should leave the caret in the query box. The tab content
    /// is realized on the next layout pass, so the focus call is posted instead of run inline.
    /// </summary>
    private void OnSearchFocusRequested(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(
            () => this.GetVisualDescendants().OfType<SearchTabView>().FirstOrDefault()?.FocusQuery(),
            DispatcherPriority.Background);

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (DataContext is ShellViewModel { IsExitRequested: false })
        {
            // Closing the window only hides it: capture keeps running in the background.
            // Quitting requires the explicit 「退出」 button (or the tray menu).
            e.Cancel = true;
            Hide();
            return;
        }

        base.OnClosing(e);
    }
}
