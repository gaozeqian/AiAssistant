using AiAssistant.Desktop.ViewModels;

namespace AiAssistant.Desktop.Tests;

[Trait("Category", "Unit")]
public sealed class MarkdownDiffTests
{
    [Fact]
    public void Compute_MarksInsertedRemovedAndUnchangedLines()
    {
        var lines = MarkdownDiff.Compute(
            "# 日报\n\n## 关键成果\n- 旧结论\n\n## 站会",
            "# 日报\n\n## 关键成果\n- 新结论\n\n## 站会");

        Assert.Contains(lines, line => line.Kind == DiffLineKind.Unchanged && line.Text == "# 日报");
        Assert.Contains(lines, line => line.Kind == DiffLineKind.Removed && line.Text == "- 旧结论");
        Assert.Contains(lines, line => line.Kind == DiffLineKind.Added && line.Text == "- 新结论");
        Assert.DoesNotContain(lines, line => line.Kind == DiffLineKind.Removed && line.Text == "## 站会");
    }

    [Fact]
    public void Compute_ReportsNoChangesForIdenticalOrEmptyBodies()
    {
        var identical = MarkdownDiff.Compute("a\nb", "a\nb");
        Assert.All(identical, line => Assert.Equal(DiffLineKind.Unchanged, line.Kind));

        var empty = MarkdownDiff.Compute(null, string.Empty);
        Assert.Empty(empty);
    }

    [Fact]
    public void Compute_HandlesPureInsertionWithoutRemovingTheExistingBody()
    {
        var lines = MarkdownDiff.Compute("a\nb", "a\nnew\nb");

        Assert.Equal(
            new[]
            {
                (DiffLineKind.Unchanged, "a"),
                (DiffLineKind.Added, "new"),
                (DiffLineKind.Unchanged, "b")
            },
            lines.Select(line => (line.Kind, line.Text)).ToArray());
    }
}
