using System.Runtime.InteropServices;
using AiAssistant.Application.Ports;

namespace AiAssistant.Platform.macOS;

/// <summary>
/// macOS idle time from CoreGraphics (combined session state). Only the time since the last
/// keyboard/mouse event is read; no key codes, text or clipboard content is touched.
/// </summary>
public sealed class MacInputIdleProbe : IInputIdleProbe
{
    private const uint CombinedSessionState = 0;
    private const uint AnyInputEventType = 0xFFFFFFFF;

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern double CGEventSourceSecondsSinceLastEventType(uint stateId, uint eventType);

    public TimeSpan? GetIdleDuration()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return null;
        }

        try
        {
            var seconds = CGEventSourceSecondsSinceLastEventType(CombinedSessionState, AnyInputEventType);
            return double.IsFinite(seconds) && seconds >= 0
                ? TimeSpan.FromSeconds(seconds)
                : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                "Platform.macOS.MacInputIdleProbe",
                ex);
            return null;
        }
    }
}
