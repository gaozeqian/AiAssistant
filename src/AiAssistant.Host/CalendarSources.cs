using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Xml.Linq;
using AiAssistant.Application.Ports;
using AiAssistant.Application.UseCases;
using AiAssistant.Core.Domain;

namespace AiAssistant.Host;

internal sealed record CalendarFetchResult(
    IReadOnlyList<CalendarEvent> Events,
    int UnsupportedRecurrenceCount);

/// <summary>Local .ics import. The file is read directly; nothing is uploaded.</summary>
internal sealed class IcsFileCalendarSource(IClock clock)
{
    internal const long MaxFileBytes = 10 * 1024 * 1024;

    public async Task<CalendarFetchResult> FetchAsync(
        string path,
        CalendarSyncRange range,
        CancellationToken ct)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            throw new FileNotFoundException("日历文件不存在。", path);
        }

        if (info.Length > MaxFileBytes)
        {
            throw new InvalidOperationException("日历文件超过 10 MB 上限。");
        }

        var content = await File.ReadAllTextAsync(path, ct);
        var parsed = IcsCalendarParser.Parse(
            content,
            CalendarSourceKind.IcsFile,
            range,
            clock.LocalTimeZone,
            clock.UtcNow);
        return new CalendarFetchResult(parsed.Events, parsed.UnsupportedRecurrenceCount);
    }
}

/// <summary>
/// Minimal CalDAV read-only client: HTTPS only, Basic auth, no redirects, 15 s timeout, and only
/// REPORT requests carrying a calendar-query. It never sends activity data to the server.
/// </summary>
internal sealed class CalDavCalendarSource(IClock clock, HttpMessageHandler? handler = null)
{
    internal const int MaxResponseBytes = 10 * 1024 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    public async Task<CalendarFetchResult> FetchAsync(
        string url,
        string? userName,
        string? password,
        CalendarSyncRange range,
        CancellationToken ct)
    {
        var uri = ValidateUri(url);
        var httpHandler = handler ?? new HttpClientHandler { AllowAutoRedirect = false };
        using var client = new HttpClient(httpHandler, disposeHandler: handler is null)
        {
            Timeout = RequestTimeout
        };
        using var request = new HttpRequestMessage(new HttpMethod("REPORT"), uri);
        // HttpClient.Timeout ends at the response headers when ReadAsStream is used; this token
        // covers the body read as well, including a server that sends headers and then stalls.
        using var overallCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        overallCts.CancelAfter(RequestTimeout);
        request.Headers.TryAddWithoutValidation("Depth", "1");
        if (!string.IsNullOrWhiteSpace(userName))
        {
            var credentials = Convert.ToBase64String(
                Encoding.UTF8.GetBytes($"{userName}:{password ?? string.Empty}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        }

        request.Content = new StringContent(
            BuildQuery(range),
            Encoding.UTF8,
            "application/xml");
        using var response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            overallCts.Token);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"CalDAV 服务器返回 {(int)response.StatusCode}。");
        }

        if (response.Content.Headers.ContentLength is > MaxResponseBytes)
        {
            throw new InvalidOperationException("CalDAV 响应超过上限。");
        }

        var body = await ReadBoundedBodyAsync(response, overallCts.Token);
        return ParseMultistatus(body, range);
    }

    private static async Task<string> ReadBoundedBodyAsync(
        HttpResponseMessage response,
        CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81_920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
            {
                throw new InvalidOperationException("CalDAV 响应超过上限。");
            }

            buffer.Write(chunk, 0, read);
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length));
    }

    private CalendarFetchResult ParseMultistatus(string body, CalendarSyncRange range)
    {
        XNamespace dav = "DAV:";
        XNamespace caldav = "urn:ietf:params:xml:ns:caldav";
        var document = XDocument.Parse(body);
        var events = new List<CalendarEvent>();
        var unsupported = 0;
        foreach (var response in document.Descendants(dav + "response"))
        {
            var calendarData = response.Descendants(caldav + "calendar-data").FirstOrDefault()?.Value;
            if (string.IsNullOrWhiteSpace(calendarData))
            {
                continue;
            }

            var parsed = IcsCalendarParser.Parse(
                calendarData,
                CalendarSourceKind.CalDav,
                range,
                clock.LocalTimeZone,
                clock.UtcNow);
            events.AddRange(parsed.Events);
            unsupported += parsed.UnsupportedRecurrenceCount;
        }

        return new CalendarFetchResult(
            events
                .GroupBy(item => item.Key, StringComparer.Ordinal)
                .Select(group => group.Last())
                .OrderBy(item => item.StartUtc)
                .ToArray(),
            unsupported);
    }

    private static Uri ValidateUri(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new ArgumentException("CalDAV 地址必须是 HTTPS URL，且不要把用户名或密码写进地址。");
        }

        return uri;
    }

    private string BuildQuery(CalendarSyncRange range)
    {
        var start = ConvertToUtcText(range.FromDate, clock.LocalTimeZone);
        var end = ConvertToUtcText(range.ToDate.AddDays(1), clock.LocalTimeZone);
        return $"""
            <?xml version="1.0" encoding="utf-8"?>
            <c:calendar-query xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
              <d:prop>
                <d:getetag/>
                <c:calendar-data/>
              </d:prop>
              <c:filter>
                <c:comp-filter name="VCALENDAR">
                  <c:comp-filter name="VEVENT">
                    <c:time-range start="{start}" end="{end}"/>
                  </c:comp-filter>
                </c:comp-filter>
              </c:filter>
            </c:calendar-query>
            """;
    }

    private static string ConvertToUtcText(DateOnly date, TimeZoneInfo zone)
    {
        var wall = DateTime.SpecifyKind(date.ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified);
        // Some zones skip local midnight on their DST transition; shift to a valid wall time
        // instead of letting ConvertTimeToUtc throw and failing every sync that day.
        for (var i = 0; i < 3 && zone.IsInvalidTime(wall); i++)
        {
            wall = wall.AddHours(1);
        }

        var utc = TimeZoneInfo.ConvertTimeToUtc(wall, zone);
        return utc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
    }
}
