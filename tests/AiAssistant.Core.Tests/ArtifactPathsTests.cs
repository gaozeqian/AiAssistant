using AiAssistant.Core.Configuration;

namespace AiAssistant.Core.Tests;

/// <summary>
/// Locks the two ways to resolve an artifact path. They used to be overloads of one method name, and
/// every single-segment call bound to the wrong one, returning a path under the current directory.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ArtifactPathsTests
{
    private static readonly (string Name, string Actual)[] WellKnownFolders =
    [
        ("bin", ArtifactPaths.Bin),
        ("obj", ArtifactPaths.Obj),
        ("publish", ArtifactPaths.Publish),
        ("staging", ArtifactPaths.Staging),
        ("dist", ArtifactPaths.Dist),
        ("cache", ArtifactPaths.Cache),
        ("test-results", ArtifactPaths.TestResults),
        ("tmp", ArtifactPaths.Tmp),
    ];

    [Fact]
    public void WellKnownFolders_SitDirectlyUnderTheRoot()
    {
        Assert.NotEmpty(WellKnownFolders);

        // Each property used to answer <current directory>/<name>/artifacts.
        foreach (var (name, actual) in WellKnownFolders)
        {
            Assert.Equal(Path.GetFullPath(Path.Combine(ArtifactPaths.Root, name)), Path.GetFullPath(actual));
        }
    }

    [Fact]
    public void Root_IsAbsoluteAndEndsWithTheArtifactsFolder()
    {
        var root = ArtifactPaths.Root;

        Assert.True(Path.IsPathFullyQualified(root));
        Assert.Equal(ArtifactPaths.DefaultRootName, Path.GetFileName(root));
    }

    [Fact]
    public void Resolve_SegmentsAreRelativeToTheRoot()
    {
        var expected = Path.GetFullPath(Path.Combine(ArtifactPaths.Root, "test-results", "reports", "daily"));

        Assert.Equal(expected, Path.GetFullPath(ArtifactPaths.Resolve("test-results", "reports", "daily")));
    }

    [Fact]
    public void Resolve_SingleSegmentIsRelativeToTheRoot()
    {
        // Resolve("tmp") and Resolve(["tmp", "x"]) must mean the same thing.
        Assert.Equal(
            Path.GetFullPath(ArtifactPaths.Resolve(["tmp"])),
            Path.GetFullPath(ArtifactPaths.Resolve("tmp")));
    }

    [Fact]
    public void Resolve_WithoutSegments_ReturnsTheRoot() => Assert.Equal(ArtifactPaths.Root, ArtifactPaths.Resolve());

    [Fact]
    public void ResolveFrom_IsRelativeToTheGivenBaseDirectory()
    {
        // ResolveFrom only computes a path; nothing is created, so any directory can stand in.
        var baseDirectory = Path.Combine(ArtifactPaths.Root, "tmp", "artifact-paths-base");

        var resolved = ArtifactPaths.ResolveFrom(baseDirectory, "test-results", "soak");

        Assert.Equal(
            Path.GetFullPath(Path.Combine(baseDirectory, ArtifactPaths.DefaultRootName, "test-results", "soak")),
            Path.GetFullPath(resolved));
    }

    [Fact]
    public void ResolveFrom_WithoutSegments_ReturnsTheBaseArtifactsFolder()
    {
        var baseDirectory = Path.Combine(ArtifactPaths.Root, "tmp", "artifact-paths-base");

        Assert.Equal(
            Path.GetFullPath(Path.Combine(baseDirectory, ArtifactPaths.DefaultRootName)),
            Path.GetFullPath(ArtifactPaths.ResolveFrom(baseDirectory)));
    }

    [Fact]
    public void ResolveFrom_RejectsAnEmptyBaseDirectory() =>
        Assert.Throws<ArgumentException>(() => ArtifactPaths.ResolveFrom(" ", "tmp"));
}
