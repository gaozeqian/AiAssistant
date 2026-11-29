namespace AiAssistant.Core.Configuration;

/// <summary>
/// Extensions whose text content may be captured from whitelisted directories. Kept in one place
/// because all three platform adapters used to carry their own copy and they had already drifted —
/// Windows was missing <c>.swift</c>, so the same file was captured on macOS/Linux and silently
/// ignored on Windows. Extension case carries no meaning, so comparison is case-insensitive
/// regardless of the platform's path-case rules.
/// </summary>
public static class TextFileExtensions
{
    private static readonly HashSet<string> Allowed = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".cs", ".swift", ".json", ".yaml", ".yml", ".xml", ".axaml",
        ".ts", ".tsx", ".js", ".py", ".sql", ".sln", ".csproj"
    };

    /// <summary>True when the extension (including the leading dot) may be captured as text.</summary>
    public static bool IsAllowed(string? extension) =>
        !string.IsNullOrEmpty(extension) && Allowed.Contains(extension);
}
