using System.Diagnostics;
using AiAssistant.Application.Ports;

namespace AiAssistant.Platform.Windows;

/// <summary>Process name plus caption of one top-level window.</summary>
internal readonly record struct WindowIdentity(string AppName, string WindowTitle);

/// <summary>
/// Window lookups shared by the activity source and the screen-capture adapter so both agree on which
/// window occupies a display. Resolving that window per monitor (instead of labelling every secondary
/// display "Desktop") is what keeps the privacy blacklist effective when more than one screen is
/// attached: the blacklist matches on app name and title, so a placeholder label never matches.
/// </summary>
internal static class Win32WindowIdentity
{
    /// <summary>
    /// Shell surfaces are not "an app the user is looking at". Reporting them as explorer/Progman would
    /// both mislabel an idle monitor and let a user accidentally blacklist the desktop itself.
    /// </summary>
    private static readonly string[] ShellSurfaceClasses =
    [
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow"
    ];

    /// <summary>Reads the identity of <paramref name="hwnd"/>; null when it carries neither title nor a process name.</summary>
    public static WindowIdentity? FromHandle(nint hwnd)
    {
        if (hwnd == 0)
        {
            return null;
        }

        var title = ReadTitle(hwnd);
        _ = Win32Native.GetWindowThreadProcessId(hwnd, out var pid);
        var appName = TryResolveProcessName((int)pid);
        if (string.IsNullOrWhiteSpace(title) && string.Equals(appName, "Unknown", StringComparison.Ordinal))
        {
            return null;
        }

        return new WindowIdentity(appName, string.IsNullOrWhiteSpace(title) ? appName : title);
    }

    /// <summary>
    /// The top-level window occupying the centre of <paramref name="display"/>. Returns null when the
    /// display shows only shell surfaces, so an idle monitor keeps the neutral "Desktop" label.
    /// The point is in physical screen coordinates, matching the monitor bounds reported by
    /// <c>GetMonitorInfoW</c> for a per-monitor-DPI-aware process.
    /// </summary>
    public static WindowIdentity? AtDisplayCenter(DisplayInfo display)
    {
        ArgumentNullException.ThrowIfNull(display);
        var point = new Win32Native.NativePoint
        {
            X = display.Left + (display.Width / 2),
            Y = display.Top + (display.Height / 2)
        };

        // WindowFromPoint returns the child control under the cursor; GA_ROOT lifts it to the
        // top-level window that the user perceives as "the app on this monitor".
        var hwnd = Win32Native.WindowFromPoint(point);
        var root = hwnd == 0 ? 0 : Win32Native.GetAncestor(hwnd, Win32Native.GaRoot);
        var top = root != 0 ? root : hwnd;
        return top == 0 || IsShellSurface(top) ? null : FromHandle(top);
    }

    /// <summary>True for the desktop, taskbar and tray surfaces that are not worth a privacy record.</summary>
    public static bool IsShellSurface(nint hwnd)
    {
        if (hwnd == 0)
        {
            return false;
        }

        var buffer = new char[64];
        var length = Win32Native.GetClassNameW(hwnd, buffer, buffer.Length);
        if (length <= 0)
        {
            return false;
        }

        var className = new string(buffer, 0, Math.Min(length, buffer.Length));
        return ShellSurfaceClasses.Contains(className, StringComparer.Ordinal);
    }

    public static string ReadTitle(nint hwnd)
    {
        var titleLength = Win32Native.GetWindowTextLengthW(hwnd);
        var titleBuffer = new char[Math.Max(titleLength + 2, 256)];
        var copied = Win32Native.GetWindowTextW(hwnd, titleBuffer, titleBuffer.Length);
        return copied > 0 ? new string(titleBuffer, 0, copied).Trim() : string.Empty;
    }

    private static string TryResolveProcessName(int pid)
    {
        if (pid <= 0)
        {
            return "Unknown";
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            return string.IsNullOrWhiteSpace(process.ProcessName) ? "Unknown" : process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // The owning process may exit between the window lookup and this call.
            return "Unknown";
        }
    }
}
