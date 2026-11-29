namespace AiAssistant.Core.Configuration;

/// <summary>
/// Path identity rules per platform. Only Linux is case-sensitive by default; Windows and macOS
/// (APFS) treat paths case-insensitively. Applying one comparer everywhere silently merges distinct
/// directories on Linux — <c>/data/A</c> and <c>/data/a</c> are different directories there — which
/// loses half of a configured whitelist without any diagnostic.
/// </summary>
public static class PlatformPaths
{
    /// <summary>Comparer for path equality and de-duplication on the current platform.</summary>
    public static StringComparer Comparer { get; } =
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    /// <summary>Comparison for path prefix / containment checks on the current platform.</summary>
    public static StringComparison Comparison { get; } =
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
}
