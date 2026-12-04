namespace AiAssistant.Application.Policies;

/// <summary>
/// Opt-in settings for the browser tab ingest route (P1-5). The route lives on the loopback listener,
/// which is itself disabled until the user enables local MCP, so this flag only narrows it further.
/// </summary>
public sealed class BrowserTabIngestOptions
{
    public static BrowserTabIngestOptions Default { get; } = new();

    /// <summary>
    /// When false the route answers 403 and never writes, even with a valid token. Settable because the
    /// desktop「隐私与控制」page switches the channel at runtime; reads are atomic and take effect on
    /// the next request instead of requiring a restart.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Domain allowlist. Empty means "any public site"; a value restricts capture to that host and its
    /// subdomains, which is what an enterprise deployment would pin.
    /// </summary>
    public IReadOnlyList<string> AllowedDomains { get; init; } = [];

    public int MaxUrlLength { get; init; } = 2048;

    public int MaxTitleLength { get; init; } = 300;

    /// <summary>Identical tab visits inside this window collapse into one event.</summary>
    public TimeSpan DuplicateWindow { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>A URL reduced to the part that identifies the page, with everything that can carry a secret removed.</summary>
public sealed record SanitizedBrowserUrl(string Url, string Host, string Path);

/// <summary>
/// Normalises a tab URL before it is stored. Query strings, fragments and embedded credentials are
/// dropped because they routinely carry session tokens, e-mail addresses and search terms; only the
/// scheme, host, port and path survive, which is enough to answer "which page was I on".
/// </summary>
public static class BrowserTabUrlSanitizer
{
    private static readonly string[] RejectedSchemes = ["file", "chrome", "edge", "about", "data", "javascript", "view-source"];

    public static bool TrySanitize(
        string? raw,
        int maxLength,
        out SanitizedBrowserUrl sanitized,
        out string reason)
    {
        sanitized = null!;
        reason = string.Empty;

        if (string.IsNullOrWhiteSpace(raw))
        {
            reason = "url-empty";
            return false;
        }

        var candidate = raw.Trim();
        if (candidate.Length > maxLength)
        {
            reason = "url-too-long";
            return false;
        }

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
        {
            reason = "url-invalid";
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            reason = RejectedSchemes.Contains(uri.Scheme, StringComparer.OrdinalIgnoreCase)
                ? "url-scheme-rejected"
                : "url-scheme-unsupported";
            return false;
        }

        // user:password@host would otherwise be persisted verbatim.
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            reason = "url-has-credentials";
            return false;
        }

        var host = uri.IdnHost;
        if (string.IsNullOrWhiteSpace(host))
        {
            reason = "url-host-missing";
            return false;
        }

        var path = string.IsNullOrEmpty(uri.AbsolutePath) ? "/" : uri.AbsolutePath;
        var port = uri.IsDefaultPort ? string.Empty : $":{uri.Port}";
        var normalized = $"{uri.Scheme.ToLowerInvariant()}://{host.ToLowerInvariant()}{port}{path}";

        sanitized = new SanitizedBrowserUrl(normalized, host.ToLowerInvariant(), path);
        return true;
    }

    /// <summary>Empty allowlist allows every host; otherwise the host must equal an entry or be its subdomain.</summary>
    public static bool IsDomainAllowed(string host, IReadOnlyList<string> allowedDomains)
    {
        if (allowedDomains.Count == 0)
        {
            return true;
        }

        foreach (var domain in allowedDomains)
        {
            var normalized = domain.Trim().TrimStart('.').ToLowerInvariant();
            if (normalized.Length == 0)
            {
                continue;
            }

            if (string.Equals(host, normalized, StringComparison.Ordinal) ||
                host.EndsWith($".{normalized}", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
