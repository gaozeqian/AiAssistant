using System.Text.RegularExpressions;
using AiAssistant.Application.Ports;

namespace AiAssistant.Processing;

public sealed record RedactionResult(string Text, int RedactionCount);

public enum SensitiveCategory
{
    Credential = 0,
    PrivateKey = 1,
    ApiKey = 2,
    PaymentCard = 3,
    IdentityDocument = 4
}

public sealed record SensitiveTextMatch(int Start, int Length, SensitiveCategory Category);

/// <summary>
/// Deterministic local redaction applied before persistence or any model call.
/// Covers credentials, tokens, private keys, e-mail/phone identifiers and long secret-like strings.
/// </summary>
public sealed partial class SensitiveDataRedactor : ITextRedactor
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(120);
    private readonly IReadOnlyList<Regex> _customPatterns;

    TextRedaction ITextRedactor.Redact(string input)
    {
        var result = Redact(input);
        return new TextRedaction(result.Text, result.RedactionCount);
    }

    public SensitiveDataRedactor(IEnumerable<string>? customPatterns = null)
    {
        _customPatterns = (customPatterns ?? [])
            .Where(pattern => !string.IsNullOrWhiteSpace(pattern))
            .Select(pattern => new Regex(pattern, RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout))
            .ToArray();
    }

    public RedactionResult Redact(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return new RedactionResult(string.Empty, 0);
        }

        var text = input;
        var count = 0;
        foreach (var (pattern, replacement, _) in BuiltInRules())
        {
            text = pattern.Replace(text, match =>
            {
                count++;
                return match.Groups.Count > 1
                    ? replacement.Replace("$1", match.Groups[1].Value, StringComparison.Ordinal)
                    : replacement;
            });
        }

        // Payment cards need a checksum, so they cannot use the plain replacement table above.
        try
        {
            text = PaymentCardRegex().Replace(text, match =>
            {
                if (!IsLuhnValid(match.Value))
                {
                    return match.Value;
                }

                count++;
                return "[REDACTED_CARD]";
            });
        }
        catch (RegexMatchTimeoutException ex)
        {
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                "Processing.SensitiveDataRedactor.Redact",
                ex);
        }

        foreach (var custom in _customPatterns)
        {
            try
            {
                text = custom.Replace(text, match =>
                {
                    count++;
                    return "[REDACTED]";
                });
            }
            catch (RegexMatchTimeoutException ex)
            {
                // A pathological user pattern must never block persistence.
                AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace("Processing.SensitiveDataRedactor.Redact", ex);
            }
        }

        return new RedactionResult(text, count);
    }

    /// <summary>
    /// High-risk spans only: credentials, private keys, API keys, identity cards and Luhn-valid
    /// payment cards. E-mail, phone and long-secret heuristics stay redaction-only because their
    /// false-positive rate is too high to justify blacking out a screenshot.
    /// </summary>
    public static IReadOnlyList<SensitiveTextMatch> DetectHighRisk(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return [];
        }

        var matches = new List<SensitiveTextMatch>();
        foreach (var (pattern, _, category) in BuiltInRules())
        {
            if (category is not { } highRiskCategory)
            {
                continue;
            }

            try
            {
                foreach (Match match in pattern.Matches(input))
                {
                    if (match.Success && match.Length > 0)
                    {
                        matches.Add(new SensitiveTextMatch(match.Index, match.Length, highRiskCategory));
                    }
                }
            }
            catch (RegexMatchTimeoutException ex)
            {
                // A pathological input must not prevent capture from continuing.
                AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                    "Processing.SensitiveDataRedactor.DetectHighRisk",
                    ex);
            }
        }

        try
        {
            foreach (Match match in PaymentCardRegex().Matches(input))
            {
                if (match.Success && IsLuhnValid(match.Value))
                {
                    matches.Add(new SensitiveTextMatch(match.Index, match.Length, SensitiveCategory.PaymentCard));
                }
            }
        }
        catch (RegexMatchTimeoutException ex)
        {
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                "Processing.SensitiveDataRedactor.DetectHighRisk",
                ex);
        }

        return matches;
    }

    private static bool IsLuhnValid(string candidate)
    {
        Span<int> digits = stackalloc int[19];
        var count = 0;
        foreach (var character in candidate)
        {
            if (!char.IsAsciiDigit(character))
            {
                continue;
            }

            if (count >= digits.Length)
            {
                return false;
            }

            digits[count++] = character - '0';
        }

        if (count is < 13 or > 19)
        {
            return false;
        }

        var sum = 0;
        var doubleDigit = false;
        for (var i = count - 1; i >= 0; i--)
        {
            var digit = digits[i];
            if (doubleDigit)
            {
                digit *= 2;
                if (digit > 9)
                {
                    digit -= 9;
                }
            }

            sum += digit;
            doubleDigit = !doubleDigit;
        }

        return sum % 10 == 0;
    }

    private static IEnumerable<(Regex Pattern, string Replacement, SensitiveCategory? HighRisk)> BuiltInRules()
    {
        yield return (CredentialAssignmentRegex(), "$1=[REDACTED]", SensitiveCategory.Credential);
        yield return (BearerTokenRegex(), "Bearer [REDACTED]", SensitiveCategory.Credential);
        yield return (KnownApiKeyRegex(), "[REDACTED_KEY]", SensitiveCategory.ApiKey);
        yield return (PrivateKeyBlockRegex(), "[REDACTED_PRIVATE_KEY]", SensitiveCategory.PrivateKey);
        yield return (EmailRegex(), "[REDACTED_EMAIL]", null);
        yield return (ChinaMobileRegex(), "[REDACTED_PHONE]", null);
        yield return (ChinaIdCardRegex(), "[REDACTED_ID]", SensitiveCategory.IdentityDocument);
        yield return (LongSecretRegex(), "[REDACTED_SECRET]", null);
    }

    /// <summary>13–19 digits with optional single separators; validity is decided by Luhn.</summary>
    [GeneratedRegex(@"(?<!\d)(?:\d[ \-]?){12,18}\d(?!\d)", RegexOptions.CultureInvariant)]
    private static partial Regex PaymentCardRegex();

    [GeneratedRegex(
        @"(?i)\b(password|passwd|pwd|secret|api[_-]?key|access[_-]?token|refresh[_-]?token)\b\s*[:=]\s*(?:""[^""\r\n]*""|'[^'\r\n]*'|[^\s,;]+)",
        RegexOptions.CultureInvariant)]
    private static partial Regex CredentialAssignmentRegex();

    [GeneratedRegex(@"(?i)\bBearer\s+[A-Za-z0-9._~+/\-]{12,}=*", RegexOptions.CultureInvariant)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"\b(?:sk|ghp|gho|ghs|xox[baprs])[-_][A-Za-z0-9_\-]{16,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex KnownApiKeyRegex();

    [GeneratedRegex(
        @"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z ]*PRIVATE KEY-----",
        RegexOptions.CultureInvariant)]
    private static partial Regex PrivateKeyBlockRegex();

    [GeneratedRegex(@"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"(?<!\d)1[3-9]\d{9}(?!\d)", RegexOptions.CultureInvariant)]
    private static partial Regex ChinaMobileRegex();

    [GeneratedRegex(@"(?<!\d)\d{17}[\dXx](?!\d)", RegexOptions.CultureInvariant)]
    private static partial Regex ChinaIdCardRegex();

    [GeneratedRegex(@"\b[A-Fa-f0-9]{32,}\b|\b[A-Za-z0-9+/]{40,}={0,2}\b", RegexOptions.CultureInvariant)]
    private static partial Regex LongSecretRegex();
}
