namespace AiAssistant.Desktop.ViewModels;

internal enum DiffLineKind
{
    Unchanged,
    Added,
    Removed
}

internal sealed record DiffLine(DiffLineKind Kind, string Text);

/// <summary>
/// Line-level LCS diff for persisted report Markdown. Reports are usually a few hundred lines, so
/// trimming the common prefix/suffix and capping the middle keeps the DP bounded. This is a
/// presentation aid only: the stored version remains the single source of truth.
/// </summary>
internal static class MarkdownDiff
{
    private const int MaxMiddleLines = 1500;

    public static IReadOnlyList<DiffLine> Compute(string? left, string? right)
    {
        var before = SplitLines(left);
        var after = SplitLines(right);

        var prefix = 0;
        while (prefix < before.Length &&
               prefix < after.Length &&
               string.Equals(before[prefix], after[prefix], StringComparison.Ordinal))
        {
            prefix++;
        }

        var suffix = 0;
        while (suffix < before.Length - prefix &&
               suffix < after.Length - prefix &&
               string.Equals(before[^(suffix + 1)], after[^(suffix + 1)], StringComparison.Ordinal))
        {
            suffix++;
        }

        var beforeMiddle = before[prefix..(before.Length - suffix)];
        var afterMiddle = after[prefix..(after.Length - suffix)];
        var lines = new List<DiffLine>(before.Length + after.Length);

        for (var index = 0; index < prefix; index++)
        {
            lines.Add(new DiffLine(DiffLineKind.Unchanged, before[index]));
        }

        if (beforeMiddle.Length > MaxMiddleLines || afterMiddle.Length > MaxMiddleLines)
        {
            // Pathological input: keep the comparison directionally useful instead of allocating a
            // multi-megabyte DP table.
            lines.AddRange(beforeMiddle.Select(line => new DiffLine(DiffLineKind.Removed, line)));
            lines.AddRange(afterMiddle.Select(line => new DiffLine(DiffLineKind.Added, line)));
        }
        else
        {
            AddMiddleDiff(lines, beforeMiddle, afterMiddle);
        }

        for (var index = before.Length - suffix; index < before.Length; index++)
        {
            lines.Add(new DiffLine(DiffLineKind.Unchanged, before[index]));
        }

        return lines;
    }

    private static void AddMiddleDiff(List<DiffLine> lines, string[] before, string[] after)
    {
        var heights = new int[before.Length + 1, after.Length + 1];
        for (var i = before.Length - 1; i >= 0; i--)
        {
            for (var j = after.Length - 1; j >= 0; j--)
            {
                heights[i, j] = string.Equals(before[i], after[j], StringComparison.Ordinal)
                    ? heights[i + 1, j + 1] + 1
                    : Math.Max(heights[i + 1, j], heights[i, j + 1]);
            }
        }

        var left = 0;
        var right = 0;
        while (left < before.Length && right < after.Length)
        {
            if (string.Equals(before[left], after[right], StringComparison.Ordinal))
            {
                lines.Add(new DiffLine(DiffLineKind.Unchanged, before[left]));
                left++;
                right++;
            }
            else if (heights[left + 1, right] >= heights[left, right + 1])
            {
                lines.Add(new DiffLine(DiffLineKind.Removed, before[left]));
                left++;
            }
            else
            {
                lines.Add(new DiffLine(DiffLineKind.Added, after[right]));
                right++;
            }
        }

        while (left < before.Length)
        {
            lines.Add(new DiffLine(DiffLineKind.Removed, before[left]));
            left++;
        }

        while (right < after.Length)
        {
            lines.Add(new DiffLine(DiffLineKind.Added, after[right]));
            right++;
        }
    }

    private static string[] SplitLines(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        return text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');
    }
}
