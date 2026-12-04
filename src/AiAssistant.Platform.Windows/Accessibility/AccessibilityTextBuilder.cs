using System.Text;

namespace AiAssistant.Platform.Windows.Accessibility;

/// <summary>
/// Joins the strings a window's accessible tree publishes into one evidence snippet. The same bounds
/// the Win32 path always had apply: per-fragment truncation, de-duplication, and a hard character
/// budget so a huge document cannot inflate an event. Password controls are filtered by the caller.
/// </summary>
internal sealed class AccessibilityTextBuilder(int maxCharacters, int maxPartLength = 512)
{
    private readonly List<string> _parts = [];
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private int _used;

    /// <summary>True once the character budget is spent; the tree walk stops instead of reading on.</summary>
    public bool IsFull => _used >= maxCharacters;

    public bool IsEmpty => _parts.Count == 0;

    /// <summary>Adds one candidate string; whitespace is collapsed and single characters are treated as noise.</summary>
    public void Add(string? value)
    {
        if (IsFull || string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var text = Collapse(value);
        if (text.Length <= 1)
        {
            return;
        }

        if (text.Length > maxPartLength)
        {
            text = text[..maxPartLength].TrimEnd();
        }

        if (text.Length <= 1 || !_seen.Add(text))
        {
            return;
        }

        _parts.Add(text);
        _used += text.Length;
    }

    public string? Build() => _parts.Count == 0 ? null : string.Join(" | ", _parts);

    private static string Collapse(string value)
    {
        var builder = new StringBuilder(value.Length);
        var pendingSpace = false;
        foreach (var character in value)
        {
            if (char.IsWhiteSpace(character))
            {
                pendingSpace = true;
                continue;
            }

            if (pendingSpace && builder.Length > 0)
            {
                builder.Append(' ');
            }

            pendingSpace = false;
            builder.Append(character);
        }

        return builder.ToString();
    }
}
