using System.Runtime.InteropServices;
using AiAssistant.Application.Diagnostics;
using AiAssistant.Application.Ports;
using AiAssistant.Platform.Linux.Desktop;

namespace AiAssistant.Platform.Linux;

/// <summary>
/// X11 idle time through the XScreenSaver extension. Wayland intentionally exposes no global
/// last-input timestamp, so the probe returns null and screenshot cadence stays unsuppressed
/// rather than pretending the user is active or idle.
/// </summary>
public sealed class LinuxInputIdleProbe(LinuxDisplayBackendState backendState) : IInputIdleProbe
{
    [StructLayout(LayoutKind.Sequential)]
    private struct XScreenSaverInfo
    {
        public nint Window;
        public int State;
        public int Kind;
        public nuint TilOrSince;
        public nuint Idle;
        public nuint EventMask;
    }

    [DllImport("libX11.so.6")]
    private static extern nint XOpenDisplay(nint displayName);

    [DllImport("libX11.so.6")]
    private static extern nint XDefaultRootWindow(nint display);

    [DllImport("libX11.so.6")]
    private static extern int XCloseDisplay(nint display);

    [DllImport("libXss.so.1")]
    private static extern int XScreenSaverQueryExtension(nint display, out int eventBase, out int errorBase);

    [DllImport("libXss.so.1")]
    private static extern nint XScreenSaverAllocInfo();

    [DllImport("libXss.so.1")]
    private static extern int XScreenSaverQueryInfo(nint display, nint drawable, nint info);

    [DllImport("libX11.so.6")]
    private static extern int XFree(nint data);

    public TimeSpan? GetIdleDuration()
    {
        if (!OperatingSystem.IsLinux() ||
            backendState.Decision.Backend != LinuxDisplayBackendKind.X11)
        {
            return null;
        }

        nint display = 0;
        nint info = 0;
        try
        {
            display = XOpenDisplay(0);
            if (display == 0)
            {
                return null;
            }

            if (XScreenSaverQueryExtension(display, out _, out _) == 0)
            {
                return null;
            }

            var root = XDefaultRootWindow(display);
            info = XScreenSaverAllocInfo();
            if (info == 0 || XScreenSaverQueryInfo(display, root, info) == 0)
            {
                return null;
            }

            var native = Marshal.PtrToStructure<XScreenSaverInfo>(info);
            var idleMilliseconds = checked((ulong)native.Idle);
            return TimeSpan.FromMilliseconds(Math.Min(idleMilliseconds, (ulong)int.MaxValue));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            SuppressedExceptionLog.Trace("Platform.Linux.LinuxInputIdleProbe", ex);
            return null;
        }
        finally
        {
            if (info != 0)
            {
                _ = XFree(info);
            }

            if (display != 0)
            {
                _ = XCloseDisplay(display);
            }
        }
    }
}
