namespace AiAssistant.Core.Configuration;

/// <summary>
/// Path containment that resolves symbolic links before comparing. A whitelisted directory can contain
/// a link to anywhere (<c>notes.md -> ~/.ssh/config</c>); the watcher reports the link path, so an
/// extension/prefix check alone lets content from outside the whitelist be captured and stored.
/// </summary>
public static class PathContainment
{
    /// <summary>
    /// True when <paramref name="candidate"/> — after resolving links — is <paramref name="root"/> or
    /// lives inside it. Returns false when either path cannot be resolved, so an unreadable link is
    /// treated as out of scope rather than trusted.
    /// </summary>
    public static bool IsWithin(string root, string candidate)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        try
        {
            var finalRoot = Resolve(root, isDirectory: true);
            var finalCandidate = Resolve(candidate, isDirectory: false);
            if (finalRoot is null || finalCandidate is null)
            {
                return false;
            }

            var normalizedRoot = Path.TrimEndingDirectorySeparator(finalRoot);
            if (string.Equals(finalCandidate, normalizedRoot, PlatformPaths.Comparison))
            {
                return true;
            }

            return finalCandidate.StartsWith(
                normalizedRoot + Path.DirectorySeparatorChar,
                PlatformPaths.Comparison);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static string? Resolve(string path, bool isDirectory)
    {
        var full = Path.GetFullPath(path);
        FileSystemInfo info = isDirectory ? new DirectoryInfo(full) : new FileInfo(full);
        var target = info.ResolveLinkTarget(returnFinalTarget: true);
        return target is null ? full : Path.GetFullPath(target.FullName);
    }
}
