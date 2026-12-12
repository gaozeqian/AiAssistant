using Avalonia;

namespace AiAssistant.Desktop.UiState;

/// <summary>
/// Keeps restored windows reachable. A placement that only touches a monitor by a few pixels (or
/// whose monitor was unplugged) is re-centered on the first work area instead of opening off-screen.
/// </summary>
public static class WindowPlacementService
{
    private const int MinVisiblePixels = 64;

    public static bool IsReachable(WindowPlacement placement, IReadOnlyList<PixelRect> workAreas)
    {
        ArgumentNullException.ThrowIfNull(placement);
        ArgumentNullException.ThrowIfNull(workAreas);
        if (placement.Width <= 0 || placement.Height <= 0)
        {
            return false;
        }

        var right = placement.X + (int)Math.Ceiling(placement.Width);
        var bottom = placement.Y + (int)Math.Ceiling(placement.Height);
        foreach (var area in workAreas)
        {
            var overlapX = Math.Min(right, area.X + area.Width) - Math.Max(placement.X, area.X);
            var overlapY = Math.Min(bottom, area.Y + area.Height) - Math.Max(placement.Y, area.Y);
            if (overlapX >= MinVisiblePixels && overlapY >= MinVisiblePixels)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Ensures the saved size respects the current minimum and, when the saved position is not
    /// reachable, centers the window on the first work area. Maximize is cleared only when the
    /// position had to be reset, so a valid maximized window still restores maximized.
    /// </summary>
    public static WindowPlacement Clamp(
        WindowPlacement placement,
        IReadOnlyList<PixelRect> workAreas,
        double minWidth,
        double minHeight)
    {
        ArgumentNullException.ThrowIfNull(placement);
        ArgumentNullException.ThrowIfNull(workAreas);

        var width = Math.Max(minWidth, placement.Width);
        var height = Math.Max(minHeight, placement.Height);
        var sized = placement with { Width = width, Height = height };

        if (workAreas.Count == 0 || IsReachable(sized, workAreas))
        {
            return sized;
        }

        var area = workAreas[0];
        return sized with
        {
            X = area.X + Math.Max(0, (area.Width - (int)Math.Ceiling(width)) / 2),
            Y = area.Y + Math.Max(0, (area.Height - (int)Math.Ceiling(height)) / 2),
            IsMaximized = false,
        };
    }
}
