namespace AiAssistant.Application.Ports;

/// <summary>
/// Reports how long the user has been idle (no keyboard or mouse input) when the platform exposes it.
/// Capture uses it to stop taking frames while nobody is at the machine; returning <c>null</c> means
/// "unknown", in which case the cadence policy falls back to content stability.
/// </summary>
public interface IInputIdleProbe
{
    TimeSpan? GetIdleDuration();
}
