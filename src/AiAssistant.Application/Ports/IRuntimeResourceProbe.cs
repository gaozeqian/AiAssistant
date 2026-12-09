namespace AiAssistant.Application.Ports;

/// <summary>Point-in-time process and storage footprint for the diagnostics page.</summary>
public sealed record RuntimeResourceSnapshot(
    double CpuPercent,
    long WorkingSetBytes,
    long DataDirectoryBytes,
    long DataDirectoryGrowthBytes,
    long DiskFreeBytes,
    DateTimeOffset SampledAtUtc);

public interface IRuntimeResourceProbe
{
    Task<RuntimeResourceSnapshot> SampleAsync(CancellationToken ct = default);
}
