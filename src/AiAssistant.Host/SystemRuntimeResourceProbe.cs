using System.Diagnostics;
using AiAssistant.Application.Diagnostics;
using AiAssistant.Application.Ports;

namespace AiAssistant.Host;

/// <summary>
/// Samples process CPU/RSS, the encrypted data directory size and free disk space. The directory
/// walk is cached for 30 seconds because the diagnostics page refreshes every five seconds.
/// </summary>
internal sealed class SystemRuntimeResourceProbe(
    string dataDirectory,
    IClock clock) : IRuntimeResourceProbe
{
    private static readonly TimeSpan DataSizeCache = TimeSpan.FromSeconds(30);

    private readonly Lock _sync = new();
    private TimeSpan? _lastProcessorTime;
    private DateTimeOffset? _lastCpuSampleUtc;
    private long? _baselineDataBytes;
    private long _lastDataBytes;
    private DateTimeOffset _lastDataSampleUtc = DateTimeOffset.MinValue;

    public Task<RuntimeResourceSnapshot> SampleAsync(CancellationToken ct = default) =>
        Task.Run(() => SampleCore(ct), ct);

    private RuntimeResourceSnapshot SampleCore(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var process = Process.GetCurrentProcess();
        var now = clock.UtcNow;
        var processorTime = process.TotalProcessorTime;

        double cpuPercent = 0;
        lock (_sync)
        {
            if (_lastProcessorTime is { } previous && _lastCpuSampleUtc is { } previousAt)
            {
                var elapsed = now - previousAt;
                if (elapsed > TimeSpan.Zero)
                {
                    cpuPercent = Math.Clamp(
                        (processorTime - previous).TotalMilliseconds /
                        elapsed.TotalMilliseconds /
                        Math.Max(1, Environment.ProcessorCount) * 100,
                        0,
                        100);
                }
            }

            _lastProcessorTime = processorTime;
            _lastCpuSampleUtc = now;
        }

        var dataBytes = GetDataDirectoryBytes(now, ct);
        lock (_sync)
        {
            _baselineDataBytes ??= dataBytes;
        }

        var baseline = _baselineDataBytes ?? dataBytes;
        var growth = Math.Max(0, dataBytes - baseline);
        return new RuntimeResourceSnapshot(
            cpuPercent,
            process.WorkingSet64,
            dataBytes,
            growth,
            GetDiskFreeBytes(),
            now);
    }

    private long GetDataDirectoryBytes(DateTimeOffset now, CancellationToken ct)
    {
        lock (_sync)
        {
            if (now - _lastDataSampleUtc < DataSizeCache && _lastDataSampleUtc != DateTimeOffset.MinValue)
            {
                return _lastDataBytes;
            }
        }

        long bytes = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dataDirectory, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    bytes += new FileInfo(file).Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A blob may be replaced by retention while we walk; skip it this round.
                    SuppressedExceptionLog.Trace("Host.SystemRuntimeResourceProbe.FileSize", ex);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SuppressedExceptionLog.Trace("Host.SystemRuntimeResourceProbe.DataDirectory", ex);
        }

        lock (_sync)
        {
            _lastDataBytes = bytes;
            _lastDataSampleUtc = now;
        }

        return bytes;
    }

    private long GetDiskFreeBytes()
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(dataDirectory));
            return string.IsNullOrWhiteSpace(root) ? 0 : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            SuppressedExceptionLog.Trace("Host.SystemRuntimeResourceProbe.DiskFree", ex);
            return 0;
        }
    }
}
