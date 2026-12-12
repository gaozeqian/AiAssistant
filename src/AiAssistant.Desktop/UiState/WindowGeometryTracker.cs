using Avalonia;
using Avalonia.Controls;

namespace AiAssistant.Desktop.UiState;

/// <summary>
/// Remembers a secondary window's normal bounds so settings/diagnostics reopen where the user left
/// them. Placement is validated against the current monitors through <see cref="WindowPlacementService"/>.
/// </summary>
public sealed class WindowGeometryTracker : IDisposable
{
    private readonly Window _window;
    private WindowPlacement? _lastNormal;
    private bool _maximizeOnOpen;
    private bool _disposed;

    public WindowGeometryTracker(Window window)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _window.PositionChanged += OnPositionChanged;
        _window.SizeChanged += OnSizeChanged;
        _window.Opened += OnOpened;
    }

    public void Apply(WindowPlacement? saved, double minWidth, double minHeight)
    {
        if (saved is null)
        {
            return;
        }

        try
        {
            var workAreas = _window.Screens.All.Select(screen => screen.WorkingArea).ToArray();
            var placement = WindowPlacementService.Clamp(saved, workAreas, minWidth, minHeight);
            _window.Width = placement.Width;
            _window.Height = placement.Height;
            if (workAreas.Length > 0)
            {
                _window.Position = new PixelPoint(placement.X, placement.Y);
            }

            _maximizeOnOpen = placement.IsMaximized;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            // Headless/test platforms may not expose a screen list; keep built-in geometry.
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                "Desktop.WindowGeometryTracker.Apply",
                ex);
        }
    }

    public WindowPlacement Capture()
    {
        if (_window.WindowState == WindowState.Maximized)
        {
            var normal = _lastNormal ?? new WindowPlacement(
                _window.Position.X,
                _window.Position.Y,
                _window.Width,
                _window.Height);
            return normal with { IsMaximized = true };
        }

        if (_window.Width > 0 && _window.Height > 0)
        {
            return new WindowPlacement(_window.Position.X, _window.Position.Y, _window.Width, _window.Height);
        }

        return _lastNormal ?? new WindowPlacement(0, 0, 0, 0);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _window.PositionChanged -= OnPositionChanged;
        _window.SizeChanged -= OnSizeChanged;
        _window.Opened -= OnOpened;
    }

    private void OnOpened(object? sender, EventArgs e)
    {
        if (!_maximizeOnOpen)
        {
            return;
        }

        _maximizeOnOpen = false;
        _window.WindowState = WindowState.Maximized;
    }

    private void OnPositionChanged(object? sender, PixelPointEventArgs e) => CaptureNormal();

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e) => CaptureNormal();

    private void CaptureNormal()
    {
        if (_window.WindowState != WindowState.Normal || _window.Width <= 0 || _window.Height <= 0)
        {
            return;
        }

        _lastNormal = new WindowPlacement(_window.Position.X, _window.Position.Y, _window.Width, _window.Height);
    }
}
