using System.Runtime.InteropServices;
using AiAssistant.Application.Ports;

namespace AiAssistant.Platform.Windows;

/// <summary>
/// Win32 idle probe over <c>GetLastInputInfo</c>. It reports keyboard/mouse idle time only — no
/// keystroke, key code or clipboard content is read, which keeps the privacy boundary intact.
/// </summary>
public sealed class WindowsInputIdleProbe : IInputIdleProbe
{
    public TimeSpan? GetIdleDuration()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var info = new Win32Native.LastInputInfo
        {
            Size = (uint)Marshal.SizeOf<Win32Native.LastInputInfo>()
        };

        if (!Win32Native.GetLastInputInfo(ref info))
        {
            return null;
        }

        // Both values are 32-bit tick counts: the unchecked subtraction is correct across the wrap,
        // and a nonsensical result (clock changed) is clamped instead of overflowing.
        var idleMilliseconds = unchecked((uint)Environment.TickCount - info.Time);
        return TimeSpan.FromMilliseconds(Math.Min(idleMilliseconds, int.MaxValue));
    }
}
