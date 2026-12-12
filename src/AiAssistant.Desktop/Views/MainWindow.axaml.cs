using System;
using AiAssistant.Desktop.UiState;
using AiAssistant.Desktop.ViewModels;
using AiAssistant.Desktop.Views.Workspaces;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AiAssistant.Desktop.Views;

public sealed partial class MainWindow : Window
{
    private readonly Dictionary<string, double> _splitterWidths = [];
    private ShellViewModel? _subscribedShell;
    private WindowPlacement? _lastNormalPlacement;
    private bool _maximizeAfterOpen;

    private const double MinSplitterWidth = 240;
    private const double MaxSplitterWidth = 620;

    public MainWindow()
    {
        InitializeComponent();
        PositionChanged += (_, _) => CaptureNormalPlacement();
    }

    /// <summary>Set by the composition root; null in tests that never persist window state.</summary>
    public DesktopUiStateStore? UiStateStore { get; set; }

    /// <summary>Applies saved geometry and remembers the page the user left open.</summary>
    public DesktopUiState? InitialUiState
    {
        get => _initialUiState;
        set
        {
            _initialUiState = value;
            ApplyInitialState(value);
        }
    }

    private DesktopUiState? _initialUiState;

    private void ApplyInitialState(DesktopUiState? state)
    {
        if (state?.SplitterWidths is { } widths)
        {
            foreach (var (key, width) in widths)
            {
                if (double.IsFinite(width) && width is >= MinSplitterWidth and <= MaxSplitterWidth)
                {
                    _splitterWidths[key] = width;
                }
            }
        }

        if (state?.MainWindow is not { } saved)
        {
            return;
        }

        try
        {
            var workAreas = Screens.All
                .Select(screen => screen.WorkingArea)
                .ToArray();
            var placement = WindowPlacementService.Clamp(saved, workAreas, MinWidth, MinHeight);
            Width = placement.Width;
            Height = placement.Height;
            if (workAreas.Length > 0)
            {
                Position = new PixelPoint(placement.X, placement.Y);
            }

            _maximizeAfterOpen = placement.IsMaximized;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            // Some headless/test platforms have no screen list. Keep the built-in geometry.
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                "Desktop.MainWindow.ApplyInitialState",
                ex);
        }
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (_maximizeAfterOpen)
        {
            _maximizeAfterOpen = false;
            WindowState = WindowState.Maximized;
        }

        CaptureNormalPlacement();
        Dispatcher.UIThread.Post(ApplySavedSplitterWidth, DispatcherPriority.Background);
    }

    private bool _autoCollapsedSidebar;

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        CaptureNormalPlacement();

        // Keep the reading pane usable at the 860px minimum; a manual Ctrl+B still wins until the
        // next threshold crossing.
        if (DataContext is ShellViewModel shell)
        {
            if (e.NewSize.Width < 1040 && !_autoCollapsedSidebar)
            {
                _autoCollapsedSidebar = true;
                shell.IsSidebarCollapsed = true;
            }
            else if (e.NewSize.Width >= 1040 && _autoCollapsedSidebar)
            {
                _autoCollapsedSidebar = false;
                shell.IsSidebarCollapsed = false;
            }
        }
    }

    private void CaptureNormalPlacement()
    {
        if (WindowState != WindowState.Normal || Width <= 0 || Height <= 0)
        {
            return;
        }

        var position = Position;
        _lastNormalPlacement = new WindowPlacement(position.X, position.Y, Width, Height);
    }

    /// <summary>
    /// Persists the last normal bounds (or the current bounds plus a maximize flag) and the current
    /// section. Called from close and from the shell's explicit shutdown path.
    /// </summary>
    public void SaveUiState()
    {
        if (UiStateStore is null)
        {
            return;
        }

        var placement = _lastNormalPlacement;
        if (WindowState == WindowState.Maximized)
        {
            var normal = placement ?? new WindowPlacement(Position.X, Position.Y, Width, Height);
            placement = normal with { IsMaximized = true };
        }
        else if (WindowState == WindowState.Normal && Width > 0 && Height > 0)
        {
            placement = new WindowPlacement(Position.X, Position.Y, Width, Height);
        }

        var shell = DataContext as ShellViewModel;
        var section = shell?.SelectedWorkspaceIndex
            ?? _initialUiState?.LastSectionIndex
            ?? 0;
        CaptureSplitterWidth();
        var state = UiStateStore.Load() with
        {
            MainWindow = placement,
            LastSectionIndex = section,
            // Auto-collapse at narrow widths is transient; only a manual choice is remembered.
            SidebarCollapsed = !_autoCollapsedSidebar && shell?.IsSidebarCollapsed == true,
            SplitterWidths = new Dictionary<string, double>(_splitterWidths),
        };
        UiStateStore.Save(state);
    }

    /// <summary>Master/detail list width for the workspace that just left the screen.</summary>
    private void CaptureSplitterWidth()
    {
        if (FindLayoutGrid() is not { } grid || grid.Tag is not string key)
        {
            return;
        }

        var width = grid.ColumnDefinitions.Count > 0
            ? grid.ColumnDefinitions[0].ActualWidth
            : 0;
        if (width is >= MinSplitterWidth and <= MaxSplitterWidth)
        {
            _splitterWidths[key] = width;
        }
    }

    private void ApplySavedSplitterWidth()
    {
        if (FindLayoutGrid() is not { } grid || grid.Tag is not string key ||
            !_splitterWidths.TryGetValue(key, out var width) ||
            width is < MinSplitterWidth or > MaxSplitterWidth)
        {
            return;
        }

        // Compact windows cap the list column; the saved wide width returns after widening.
        var effective = Bounds.Width > 0 && Bounds.Width < 1100
            ? Math.Min(width, 300)
            : width;
        grid.ColumnDefinitions[0].Width = new GridLength(effective);

        var splitter = grid.GetVisualDescendants().OfType<GridSplitter>().FirstOrDefault();
        if (splitter is not null && !ReferenceEquals(splitter, _splitter))
        {
            if (_splitter is not null)
            {
                _splitter.DragCompleted -= OnSplitterDragCompleted;
            }

            _splitter = splitter;
            _splitter.DragCompleted += OnSplitterDragCompleted;
        }

        _splitterKey = key;
    }

    private Grid? FindLayoutGrid() =>
        this.GetVisualDescendants().OfType<Grid>().FirstOrDefault(grid => grid.Name == "LayoutGrid");

    private GridSplitter? _splitter;
    private string? _splitterKey;

    private void OnSplitterDragCompleted(object? sender, Avalonia.Input.VectorEventArgs e)
    {
        if (_splitterKey is not { } key || FindLayoutGrid() is not { } grid)
        {
            return;
        }

        var width = grid.ColumnDefinitions[0].ActualWidth;
        if (width is >= MinSplitterWidth and <= MaxSplitterWidth)
        {
            _splitterWidths[key] = width;
        }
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
            _subscribedShell.HideRequested -= OnHideRequested;
            _subscribedShell.PropertyChanged -= OnShellPropertyChanged;
        }

        _subscribedShell = DataContext as ShellViewModel;
        if (_subscribedShell is not null)
        {
            _subscribedShell.SearchFocusRequested += OnSearchFocusRequested;
            _subscribedShell.HideRequested += OnHideRequested;
            _subscribedShell.PropertyChanged += OnShellPropertyChanged;
            Dispatcher.UIThread.Post(ApplySavedSplitterWidth, DispatcherPriority.Background);
        }
    }

    private void OnShellPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.SelectedWorkspaceIndex))
        {
            Dispatcher.UIThread.Post(ApplySavedSplitterWidth, DispatcherPriority.Background);
        }
    }

    /// <summary>Ctrl+W / menu hide. Without a tray, hiding would strand capture, so close instead.</summary>
    private void OnHideRequested()
    {
        if (TrayAvailable)
        {
            Hide();
            return;
        }

        Close();
    }

    /// <summary>
    /// Ctrl+F switches to the search tab and should leave the caret in the query box. The tab content
    /// is realized on the next layout pass, so the focus call is posted instead of run inline.
    /// </summary>
    private void OnSearchFocusRequested(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(
            () => this.GetVisualDescendants().OfType<SearchView>().FirstOrDefault()?.FocusQuery(),
            DispatcherPriority.Background);

    /// <summary>False on desktops without StatusNotifier/AppIndicator; closing must then exit.</summary>
    public bool TrayAvailable { get; set; } = true;

    /// <summary>Set by the shell application so a tray-less close can stop the lifetime cleanly.</summary>
    public Action? ShutdownRequested { get; set; }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        SaveUiState();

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
