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

    /// <summary>False on desktops without StatusNotifier/AppIndicator; closing must then exit.</summary>
    public bool TrayAvailable { get; set; } = true;

    /// <summary>Set by the shell application so a tray-less close can stop the lifetime cleanly.</summary>
    public Action? ShutdownRequested { get; set; }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (DataContext is ShellViewModel shell && !shell.IsExitRequested)
        {
            e.Cancel = true;
            if (!TrayAvailable)
            {
                // No tray means hiding would leave capture running with no reachable UI.
                shell.IsExitRequested = true;
                ShutdownRequested?.Invoke();
                return;
            }

            // Closing the window only hides it: capture keeps running in the background.
            // Quitting requires the explicit 「退出」 button (or the tray menu).
            Hide();
            return;
        }

        base.OnClosing(e);
    }
}
