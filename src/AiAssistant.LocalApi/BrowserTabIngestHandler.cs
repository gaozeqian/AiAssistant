using System.Globalization;
using System.Text.Json;
using AiAssistant.Application.Policies;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using Microsoft.Extensions.Logging;

namespace AiAssistant.LocalApi;

/// <summary>Outcome of one tab report; the reason is a stable machine-readable token, never user text.</summary>
public sealed record BrowserTabIngestResult(bool Stored, string Reason);

/// <summary>
/// Validates and stores a tab reported by the browser extension. Everything that can identify a page
/// beyond "which page was open" is removed before it reaches the encrypted store: the query string and
/// fragment are dropped, the title is redacted, incognito tabs and blacklisted titles are rejected, and
/// identical visits inside the dedupe window collapse into one event.
/// </summary>
public sealed class BrowserTabIngestHandler(
    IEventRepository repository,
    IClock clock,
    PrivacyBlacklistPolicy blacklist,
    ITextRedactor redactor,
    BrowserTabIngestOptions options,
    ILogger<BrowserTabIngestHandler> logger,
    ICaptureCoordinator? captureCoordinator = null)
{
    private const int RecentCapacity = 256;

    private readonly Lock _sync = new();
    private readonly Dictionary<string, DateTimeOffset> _recent = new(StringComparer.Ordinal);

    public async Task<BrowserTabIngestResult> HandleAsync(string body, CancellationToken ct)
    {
        if (!options.Enabled)
        {
            return new BrowserTabIngestResult(false, "ingest-disabled");
        }

        // Pausing capture must stop every evidence channel, not only the screen pipeline.
        if (captureCoordinator?.IsPaused == true)
        {
            return new BrowserTabIngestResult(false, "capture-paused");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return new BrowserTabIngestResult(false, "payload-invalid");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new BrowserTabIngestResult(false, "payload-invalid");
            }

            if (ReadBoolean(root, "incognito"))
            {
                return new BrowserTabIngestResult(false, "incognito-rejected");
            }

            var rawUrl = ReadString(root, "url");
            if (!BrowserTabUrlSanitizer.TrySanitize(rawUrl, options.MaxUrlLength, out var url, out var urlReason))
            {
                return new BrowserTabIngestResult(false, urlReason);
            }

            if (!BrowserTabUrlSanitizer.IsDomainAllowed(url.Host, options.AllowedDomains))
            {
                return new BrowserTabIngestResult(false, "domain-not-allowed");
            }

            var appName = ResolveBrowserName(ReadString(root, "browser"));
            var title = NormalizeTitle(ReadString(root, "title"), url);
            if (blacklist.IsExcluded(appName, title))
            {
                return new BrowserTabIngestResult(false, "blacklisted");
            }

            var now = clock.Now();
            if (IsDuplicate(url.Url, title, now.OccurredAtUtc))
            {
                return new BrowserTabIngestResult(false, "duplicate");
            }

            var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["browser.url"] = url.Url,
                ["browser.host"] = url.Host,
                ["browser.path"] = url.Path,
                ["browser.audible"] = ReadBoolean(root, "audible") ? "true" : "false",
                ["capture.trigger"] = "browser-tab"
            };

            var activityEvent = new ActivityEvent(
                StableId.NewEventId(now.OccurredAtUtc),
                now,
                SourceKind.BrowserTab,
                appName,
                title,
                extractedText: null,
                metadata: metadata);

            try
            {
                await repository.AppendWithMediaBatchAsync(
                    [new EventWithMediaWrite(activityEvent)],
                    ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Never surface storage details to the extension; keep the reason stable.
                logger.LogWarning("Browser tab event was not persisted ({ExceptionType}).", ex.GetType().Name);
                return new BrowserTabIngestResult(false, "store-failed");
            }

            return new BrowserTabIngestResult(true, "stored");
        }
    }

    /// <summary>Collapses repeated reports of the same tab; the extension reports on activation and URL change.</summary>
    private bool IsDuplicate(string url, string title, DateTimeOffset nowUtc)
    {
        var key = $"{url}\u001F{title}";
        lock (_sync)
        {
            if (_recent.TryGetValue(key, out var last) && nowUtc - last < options.DuplicateWindow)
            {
                return true;
            }

            if (_recent.Count >= RecentCapacity)
            {
                _recent.Clear();
            }

            _recent[key] = nowUtc;
            return false;
        }
    }

    private string NormalizeTitle(string? rawTitle, SanitizedBrowserUrl url)
    {
        var title = string.IsNullOrWhiteSpace(rawTitle) ? url.Host : rawTitle.Trim();
        title = string.Join(' ', title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (title.Length > options.MaxTitleLength)
        {
            title = title[..options.MaxTitleLength];
        }

        // Titles routinely contain account names, ticket ids and e-mail addresses.
        return redactor.Redact(title).Text;
    }

    private static string ResolveBrowserName(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "chrome" or "chromium" => "Chrome",
        "edge" or "msedge" => "Edge",
        "firefox" or "gecko" => "Firefox",
        "safari" => "Safari",
        "brave" => "Brave",
        "arc" => "Arc",
        "vivaldi" => "Vivaldi",
        "opera" => "Opera",
        null or "" => "Browser",
        _ => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(raw.Trim())
    };

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool ReadBoolean(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}
