using AiAssistant.Application.Ports;
using Microsoft.Extensions.Logging;

namespace AiAssistant.Host;

/// <summary>
/// Pulls the calendar once at startup and then every six hours while a source is configured. Sync is
/// read-only and never runs during report generation. A disabled calendar makes no requests.
/// </summary>
internal sealed class CalendarSyncWorker(
    ICalendarSyncService sync,
    IUserPreferencesAdmin preferences,
    ILogger<CalendarSyncWorker> logger) : IAsyncDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public void Start()
    {
        if (_loop is not null)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        _loop = RunAsync(_cts.Token);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        await TrySyncAsync(ct);
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                await TrySyncAsync(ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown.
        }
    }

    private async Task TrySyncAsync(CancellationToken ct)
    {
        if (preferences.Current.CalendarSource is null)
        {
            return;
        }

        try
        {
            var result = await sync.SyncAsync(ct);
            if (!result.Success)
            {
                logger.LogInformation("Scheduled calendar sync skipped: {Reason}.", result.Message);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Scheduled calendar sync degraded with {ExceptionType}.", ex.GetType().Name);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is null)
        {
            return;
        }

        await _cts.CancelAsync();
        if (_loop is not null)
        {
            try
            {
                await _loop;
            }
            catch (OperationCanceledException)
            {
                // Expected on shutdown.
            }
        }

        _cts.Dispose();
        _cts = null;
        _loop = null;
    }
}
