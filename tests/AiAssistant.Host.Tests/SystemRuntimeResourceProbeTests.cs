using AiAssistant.Application.Ports;
using AiAssistant.Testing.Common;

namespace AiAssistant.Host.Tests;

[Trait("Category", "Unit")]
public sealed class SystemRuntimeResourceProbeTests
{
    [Fact]
    public async Task Sample_ReportsProcessDataAndDiskMetrics()
    {
        using var directory = new TempArtifactDirectory("runtime-resources");
        var payload = Path.Combine(directory.Path, "activity.db");
        await File.WriteAllBytesAsync(payload, new byte[4096]);
        var probe = new SystemRuntimeResourceProbe(directory.Path, new SystemClock());

        var sample = await probe.SampleAsync(CancellationToken.None);

        Assert.True(sample.WorkingSetBytes > 0);
        Assert.True(sample.DataDirectoryBytes >= 4096);
        Assert.Equal(0, sample.DataDirectoryGrowthBytes);
        Assert.True(sample.DiskFreeBytes >= 0);
        Assert.InRange(sample.CpuPercent, 0, 100);
    }
}
