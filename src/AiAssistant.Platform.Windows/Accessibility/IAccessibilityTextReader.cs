namespace AiAssistant.Platform.Windows.Accessibility;

/// <summary>
/// Reads the text one window exposes through its accessibility tree. An empty result is meaningful: it
/// tells the capture pipeline the window publishes nothing readable, which is what triggers the
/// periodic OCR frame instead of a text refresh.
/// </summary>
public interface IAccessibilityTextReader
{
    /// <summary>
    /// Returns the window's visible text, already trimmed and bounded by
    /// <paramref name="maxCharacters"/>; <c>null</c> or whitespace when the window exposes none.
    /// </summary>
    Task<string?> ReadAsync(nint windowHandle, int maxCharacters, CancellationToken ct);
}
