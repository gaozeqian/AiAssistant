namespace AiAssistant.Application.Ports;

/// <summary>
/// User-facing desktop notification. Implementations are best-effort and must never block work.
/// <see cref="ActivationArguments"/> is a fixed app argument such as <c>--show-reports</c>;
/// platforms that support click actions relaunch the app with it to open the relevant page.
/// </summary>
public sealed record DesktopNotification(
    string Title,
    string Message,
    string? ActivationArguments = null);

public interface IDesktopNotificationService
{
    Task NotifyAsync(DesktopNotification notification, CancellationToken ct = default);
}
