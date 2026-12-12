namespace AiAssistant.Desktop.UiState;

/// <summary>
/// Last normal window bounds. Position is in screen pixels (as Avalonia reports it); size is in
/// logical units. Maximized windows keep the last normal bounds so restoring returns to a sensible
/// size instead of the full work area.
/// </summary>
public sealed record WindowPlacement(
    int X,
    int Y,
    double Width,
    double Height,
    bool IsMaximized = false);
