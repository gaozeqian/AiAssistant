using System.Globalization;
using System.Runtime.InteropServices;

namespace AiAssistant.Platform.Linux.X11;

/// <summary>One output rectangle in root-window coordinates (a RandR 1.5 monitor).</summary>
public sealed record X11Monitor(
    string Id,
    string Name,
    int X,
    int Y,
    int Width,
    int Height,
    bool IsPrimary)
{
    public int CenterX => X + (Width / 2);

    public int CenterY => Y + (Height / 2);

    public bool Contains(int x, int y) => x >= X && x < X + Width && y >= Y && y < Y + Height;
}

/// <summary>One EWMH client window with its absolute root-window geometry and identity.</summary>
public sealed record X11WindowRef(
    nint Window,
    int X,
    int Y,
    int Width,
    int Height,
    string AppName,
    string WindowTitle)
{
    public bool Contains(int x, int y) => x >= X && x < X + Width && y >= Y && y < Y + Height;
}

/// <summary>
/// Pure geometry selection for multi-monitor capture. Kept free of P/Invoke so the behaviour that
/// decides which window a display "shows" is unit-testable without an X server.
/// </summary>
public static class X11DisplayLayout
{
    /// <summary>Monitor containing the point; falls back to the primary monitor, then the first one.</summary>
    public static X11Monitor? MonitorAt(IReadOnlyList<X11Monitor> monitors, int x, int y)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        foreach (var monitor in monitors)
        {
            if (monitor.Contains(x, y))
            {
                return monitor;
            }
        }

        return PrimaryMonitor(monitors);
    }

    public static X11Monitor? PrimaryMonitor(IReadOnlyList<X11Monitor> monitors)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        foreach (var monitor in monitors)
        {
            if (monitor.IsPrimary)
            {
                return monitor;
            }
        }

        return monitors.Count == 0 ? null : monitors[0];
    }

    /// <summary>
    /// Topmost window containing the point. The input is EWMH stacking order (bottom to top), so the
    /// last match is the window the user actually sees there. Null means the point shows the desktop.
    /// </summary>
    public static X11WindowRef? TopWindowAt(IReadOnlyList<X11WindowRef> windowsBottomToTop, int x, int y)
    {
        ArgumentNullException.ThrowIfNull(windowsBottomToTop);
        for (var index = windowsBottomToTop.Count - 1; index >= 0; index--)
        {
            if (windowsBottomToTop[index].Contains(x, y))
            {
                return windowsBottomToTop[index];
            }
        }

        return null;
    }
}

/// <summary>Xlib queries backing <see cref="X11DisplayLayout"/>. Every failure degrades to null.</summary>
internal static class X11DisplayQueries
{
    /// <summary>
    /// Set once the RandR probe fails so a capture running every 400 ms does not throw a
    /// DllNotFoundException/EntryPointNotFoundException on every tick.
    /// </summary>
    private static bool _randrUnavailable;

    /// <summary>
    /// RandR 1.5 monitors, or a single root-sized monitor when libXrandr or the monitors API is
    /// unavailable (older servers, Xvfb) so capture keeps working exactly as before.
    /// </summary>
    public static IReadOnlyList<X11Monitor> QueryMonitors(nint display, nint root, int rootWidth, int rootHeight)
    {
        if (_randrUnavailable)
        {
            return [new X11Monitor("root", "1", 0, 0, rootWidth, rootHeight, IsPrimary: true)];
        }

        try
        {
            var monitorsPointer = X11Native.XRRGetMonitors(display, root, 1, out var count);
            if (monitorsPointer != 0)
            {
                try
                {
                    var monitors = ReadMonitors(monitorsPointer, count);
                    if (monitors.Count > 0)
                    {
                        return monitors;
                    }
                }
                finally
                {
                    X11Native.XRRFreeMonitors(monitorsPointer);
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            // libXrandr is not installed: the composite root window below is the documented fallback.
            _randrUnavailable = true;
        }

        return [new X11Monitor("root", "1", 0, 0, rootWidth, rootHeight, IsPrimary: true)];
    }

    private static List<X11Monitor> ReadMonitors(nint monitorsPointer, int count)
    {
        var monitors = new List<X11Monitor>(Math.Max(0, count));
        var stride = Marshal.SizeOf<X11Native.XrrMonitorInfo>();
        for (var index = 0; index < count; index++)
        {
            var info = Marshal.PtrToStructure<X11Native.XrrMonitorInfo>(monitorsPointer + (index * stride));
            if (info.Width <= 0 || info.Height <= 0)
            {
                continue;
            }

            var name = (index + 1).ToString(CultureInfo.InvariantCulture);
            monitors.Add(new X11Monitor($"monitor-{name}", name, info.X, info.Y, info.Width, info.Height, info.Primary != 0));
        }

        return monitors;
    }

    /// <summary>
    /// EWMH client windows in bottom-to-top stacking order, or null when the window manager does not
    /// publish <c>_NET_CLIENT_LIST_STACKING</c>. Null means "cannot attribute": callers must not store
    /// frames whose pixels they cannot name.
    /// </summary>
    public static IReadOnlyList<X11WindowRef>? TryQueryClientWindows(nint display, nint root)
    {
        var stackingAtom = X11Native.XInternAtom(display, "_NET_CLIENT_LIST_STACKING", true);
        if (stackingAtom == 0)
        {
            return null;
        }

        var atoms = new Atoms(
            X11Native.XInternAtom(display, "_NET_WM_PID", true),
            X11Native.XInternAtom(display, "_NET_WM_NAME", true),
            X11Native.XInternAtom(display, "_NET_WM_STATE", true),
            X11Native.XInternAtom(display, "_NET_WM_STATE_HIDDEN", true),
            X11Native.XInternAtom(display, "UTF8_STRING", true));

        nint data = 0;
        try
        {
            if (X11Native.XGetWindowProperty(
                    display, root, stackingAtom, 0, 4096, false, 0,
                    out _, out var format, out var count, out _, out data) != 0 ||
                data == 0 ||
                format != 32 ||
                count == 0)
            {
                return null;
            }

            var windows = new List<X11WindowRef>((int)count);
            for (var index = 0; index < (int)count; index++)
            {
                var window = (nint)ReadXId(data, index);
                if (window == 0 || IsHidden(display, window, atoms))
                {
                    continue;
                }

                if (!TryReadGeometry(display, root, window, out var x, out var y, out var width, out var height) ||
                    width <= 1 ||
                    height <= 1)
                {
                    continue;
                }

                var (appName, title) = ReadIdentity(display, window, atoms);
                windows.Add(new X11WindowRef(window, x, y, width, height, appName, title));
            }

            return windows;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return null;
        }
        finally
        {
            if (data != 0)
            {
                _ = X11Native.XFree(data);
            }
        }
    }

    /// <summary>
    /// Absolute geometry of a client window in root coordinates. Reparenting window managers own the
    /// frame, so the client's own origin has to be translated instead of trusting its parent offset.
    /// </summary>
    private static bool TryReadGeometry(
        nint display,
        nint root,
        nint window,
        out int x,
        out int y,
        out int width,
        out int height)
    {
        x = 0;
        y = 0;
        width = 0;
        height = 0;
        if (X11Native.XGetGeometry(display, window, out _, out _, out _, out var windowWidth, out var windowHeight, out _, out _) == 0)
        {
            return false;
        }

        // A failure here means a race with the window being destroyed; skip it.
        if (!X11Native.XTranslateCoordinates(display, window, root, 0, 0, out var absoluteX, out var absoluteY, out _))
        {
            return false;
        }

        x = absoluteX;
        y = absoluteY;
        width = (int)windowWidth;
        height = (int)windowHeight;
        return true;
    }

    /// <summary>Iconified windows keep their stacking slot but are not visible on any monitor.</summary>
    private static bool IsHidden(nint display, nint window, Atoms atoms)
    {
        if (atoms.State == 0 || atoms.HiddenState == 0)
        {
            return false;
        }

        nint data = 0;
        try
        {
            if (X11Native.XGetWindowProperty(
                    display, window, atoms.State, 0, 64, false, 0,
                    out _, out var format, out var count, out _, out data) != 0 ||
                data == 0 ||
                format != 32 ||
                count == 0)
            {
                return false;
            }

            for (var index = 0; index < (int)count; index++)
            {
                if ((nuint)ReadXId(data, index) == atoms.HiddenState)
                {
                    return true;
                }
            }

            return false;
        }
        finally
        {
            if (data != 0)
            {
                _ = X11Native.XFree(data);
            }
        }
    }

    private static (string AppName, string WindowTitle) ReadIdentity(nint display, nint window, Atoms atoms)
    {
        var pid = atoms.Pid == 0 ? 0 : ReadCardinal(display, window, atoms.Pid);
        var appName = pid is > 0 and <= int.MaxValue ? ReadProcessName((int)pid) : "Unknown";
        var title = ReadUtf8Name(display, window, atoms) ?? ReadWmName(display, window) ?? appName;
        return (appName, title);
    }

    private static long ReadCardinal(nint display, nint window, nuint property)
    {
        nint data = 0;
        try
        {
            if (X11Native.XGetWindowProperty(
                    display, window, property, 0, 1, false, 0,
                    out _, out var format, out var count, out _, out data) != 0 ||
                data == 0 ||
                format != 32 ||
                count == 0)
            {
                return 0;
            }

            return ReadXId(data, 0);
        }
        finally
        {
            if (data != 0)
            {
                _ = X11Native.XFree(data);
            }
        }
    }

    /// <summary>Modern UTF-8 window title; <c>XFetchName</c> (latin-1 WM_NAME) is the fallback.</summary>
    private static string? ReadUtf8Name(nint display, nint window, Atoms atoms)
    {
        if (atoms.Name == 0 || atoms.Utf8 == 0)
        {
            return null;
        }

        nint data = 0;
        try
        {
            if (X11Native.XGetWindowProperty(
                    display, window, atoms.Name, 0, 1024, false, atoms.Utf8,
                    out var actualType, out var format, out var count, out _, out data) != 0 ||
                data == 0 ||
                format != 8 ||
                count == 0 ||
                actualType != atoms.Utf8)
            {
                return null;
            }

            var text = Marshal.PtrToStringUTF8(data)?.Trim();
            return string.IsNullOrEmpty(text) ? null : text;
        }
        finally
        {
            if (data != 0)
            {
                _ = X11Native.XFree(data);
            }
        }
    }

    private static string? ReadWmName(nint display, nint window)
    {
        nint namePointer = 0;
        try
        {
            if (X11Native.XFetchName(display, window, out namePointer) == 0 || namePointer == 0)
            {
                return null;
            }

            var text = Marshal.PtrToStringUTF8(namePointer)?.Trim();
            return string.IsNullOrEmpty(text) ? null : text;
        }
        finally
        {
            if (namePointer != 0)
            {
                _ = X11Native.XFree(namePointer);
            }
        }
    }

    internal static string ReadProcessName(int pid)
    {
        if (pid <= 0)
        {
            return "Unknown";
        }

        try
        {
            return File.ReadAllText($"/proc/{pid}/comm").Trim() is { Length: > 0 } name ? name : "Unknown";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "Unknown";
        }
    }

    /// <summary>Xlib returns format-32 items as C longs, so a 64-bit build must read 8-byte slots.</summary>
    private static long ReadXId(nint data, int index) =>
        nint.Size == 8 ? Marshal.ReadInt64(data + (index * 8)) : Marshal.ReadInt32(data + (index * 4));

    private readonly record struct Atoms(
        nuint Pid,
        nuint Name,
        nuint State,
        nuint HiddenState,
        nuint Utf8);
}
