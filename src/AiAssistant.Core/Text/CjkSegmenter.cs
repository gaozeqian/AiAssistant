using System.Text;

namespace AiAssistant.Core.Text;

/// <summary>
/// Splits CJK runs into one token per character so FTS5's <c>unicode61</c> tokenizer can answer
/// Chinese substring queries. Without this a whole run of CJK characters becomes a single token, and
/// "世界" would not match "今天在世界银行开会" — the reason a plain FTS5 migration is unusable here.
/// Queries are segmented the same way and wrapped as a phrase, so adjacent characters must appear in
/// order, which is the same semantics as <c>LIKE '%kw%'</c>.
/// </summary>
public static class CjkSegmenter
{
    /// <summary>CJK ideographs, kana and hangul: scripts written without word separators.</summary>
    public static bool IsCjk(char ch) =>
        ch is >= '\u4E00' and <= '\u9FFF' or   // CJK Unified Ideographs
            >= '\u3400' and <= '\u4DBF' or     // Extension A
            >= '\uF900' and <= '\uFAFF' or     // Compatibility Ideographs
            >= '\u3040' and <= '\u30FF' or     // Hiragana + Katakana
            >= '\uAC00' and <= '\uD7AF';       // Hangul syllables

    /// <summary>Inserts a space between adjacent CJK characters; other text is left untouched.</summary>
    public static string Segment(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(text.Length + (text.Length / 2));
        foreach (var ch in text)
        {
            if (!IsCjk(ch))
            {
                builder.Append(ch);
                continue;
            }

            if (builder.Length > 0 && builder[^1] != ' ')
            {
                builder.Append(' ');
            }

            builder.Append(ch).Append(' ');
        }

        return builder.ToString().Trim();
    }

    /// <summary>
    /// Builds an FTS5 phrase expression from a user query. Returns an empty string when the query has
    /// no usable content, in which case the caller should fall back to an unfiltered query.
    /// </summary>
    public static string ToMatchExpression(string? query)
    {
        var segmented = Segment(query);
        if (segmented.Length == 0)
        {
            return string.Empty;
        }

        // Quotes inside a user query would terminate the phrase early; collapse them to spaces.
        var sanitized = segmented.Replace('"', ' ');
        return string.Create(segmented.Length + 2, sanitized, static (span, value) =>
        {
            span[0] = '"';
            value.AsSpan().CopyTo(span[1..]);
            span[^1] = '"';
        });
    }
}
