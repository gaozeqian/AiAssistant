using AiAssistant.Application.Ports;
using AiAssistant.Core.Configuration;
using AiAssistant.Testing.Common;

namespace AiAssistant.Host.Tests;

[Trait("Category", "Unit")]
public sealed class CliSupportTests
{
    [Fact]
    public void ResolveOutputDirectory_DefaultsToTheDocumentedReportsFolder()
    {
        // docs/reference/cli.md promises artifacts/test-results/reports/. The resolver used to hand
        // back <current directory>/test-results/artifacts/reports/reports instead.
        var directory = CliSupport.ResolveOutputDirectory([], "reports");

        Assert.Equal(
            Path.GetFullPath(ArtifactPaths.Resolve("test-results", "reports")),
            Path.GetFullPath(directory));
    }

    [Fact]
    public void ResolveOutputDirectory_HonoursTheOutputOption()
    {
        var directory = CliSupport.ResolveOutputDirectory(["--output", "custom-folder"], "reports");

        Assert.Equal(Path.GetFullPath("custom-folder"), directory);
    }

    [Fact]
    public void ResolveBenchmarkOutput_DefaultsUnderTheBenchmarkFolder()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 11, 8, 30, 0, TimeSpan.Zero));

        var path = CliSupport.ResolveBenchmarkOutput([], "model", clock);

        Assert.Equal(
            Path.GetFullPath(ArtifactPaths.Resolve("test-results", "benchmarks", "model-20261211-083000.md")),
            Path.GetFullPath(path));
    }

    [Fact]
    public void ResolveBenchmarkOutput_HonoursTheOutputOption()
    {
        var path = CliSupport.ResolveBenchmarkOutput(["--output", "result.md"], "model", new FakeClock());

        Assert.Equal(Path.GetFullPath("result.md"), path);
    }
}
