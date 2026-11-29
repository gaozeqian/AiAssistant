namespace AiAssistant.Application.Ports;

/// <summary>
/// Optional companion to <see cref="IReportJobQueue"/>: lets the worker sleep until work arrives
/// instead of polling the encrypted store every second. Implementations that do not provide it fall
/// back to timed polling, so fakes and alternative stores keep working unchanged.
/// </summary>
public interface IReportJobQueueWakeup
{
    /// <summary>Signals that a new job was enqueued.</summary>
    void SignalWork();

    /// <summary>Waits until work is signalled or <paramref name="timeout"/> elapses.</summary>
    Task WaitForWorkAsync(TimeSpan timeout, CancellationToken ct);
}
