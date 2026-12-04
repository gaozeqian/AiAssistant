namespace AiAssistant.Platform.Windows.Accessibility;

/// <summary>
/// Chromium builds the web-contents accessibility tree lazily: a bare UI Automation query returns the
/// browser frame (toolbar, tab strip) and nothing from the page. Requesting the window's MSAA root is the
/// gesture assistive clients perform, and it flips the renderer into accessibility mode within a few
/// hundred milliseconds. One request per window per process is enough, so the set is bounded.
/// </summary>
internal sealed class CompositedWindowPrimer
{
    private const int Capacity = 32;
    private static readonly Guid IidIAccessible = new("618736E0-3C3D-11CF-810C-00AA00389B71");

    /// <summary>Shared so the "already primed" knowledge outlives one extractor instance.</summary>
    internal static CompositedWindowPrimer Shared { get; } = new();

    private readonly HashSet<nint> _primed = [];
    private readonly Lock _sync = new();

    /// <summary>Returns true exactly once per window so the caller can wait for the renderer to catch up.</summary>
    public bool Prime(nint windowHandle)
    {
        if (!OperatingSystem.IsWindows() || windowHandle == 0)
        {
            return false;
        }

        lock (_sync)
        {
            if (!_primed.Add(windowHandle))
            {
                return false;
            }

            if (_primed.Count > Capacity)
            {
                // Cheap bound: the foreground window is the only one that matters, so a reset loses nothing.
                _primed.Clear();
                _primed.Add(windowHandle);
            }
        }

        _ = Win32Native.AccessibleObjectFromWindow(windowHandle, Win32Native.ObjidClient, IidIAccessible, out _);
        return true;
    }
}
