namespace AiAssistant.Application.Ports;

/// <summary>User-facing desktop notification. Implementations are best-effort and must never block work.</summary>
public sealed record DesktopNotification(string Title, string Message);

public interface IDesktopNotificationService
{
    Task NotifyAsync(DesktopNotification notification, CancellationToken ct = default);
}
