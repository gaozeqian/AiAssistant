using System.Net;
using System.Text;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;

namespace AiAssistant.Host.Tests;

[Trait("Category", "Unit")]
public sealed class CalDavCalendarSourceTests
{
    private static readonly CalendarSyncRange Range =
        new(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31));

    [Fact]
    public async Task Fetch_SendsReadOnlyReportWithBasicAuth_AndParsesCalendarData()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.MultiStatus)
        {
            Content = new StringContent(Multistatus, Encoding.UTF8, "application/xml")
        });
        var source = new CalDavCalendarSource(new SystemClock(), handler);

        var result = await source.FetchAsync(
            "https://cal.example.test/calendars/user/",
            "alice",
            "secret",
            Range,
            CancellationToken.None);

        var item = Assert.Single(result.Events);
        Assert.Equal("团队同步", item.Summary);
        Assert.Equal(CalendarSourceKind.CalDav, item.Source);
        Assert.NotNull(handler.LastRequest);
        Assert.Equal("REPORT", handler.LastRequest!.Method.Method);
        Assert.Equal("1", handler.LastRequest.Headers.GetValues("Depth").Single());
        Assert.Equal(
            "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("alice:secret")),
            handler.LastRequest.Headers.Authorization?.ToString());
        Assert.Contains("calendar-query", handler.LastBody, StringComparison.Ordinal);
        Assert.Contains("time-range", handler.LastBody, StringComparison.Ordinal);
        Assert.DoesNotContain("活动", handler.LastBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Fetch_RejectsOversizedResponse()
    {
        var source = new CalDavCalendarSource(new SystemClock(), new RecordingHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.MultiStatus)
            {
                Content = new ByteArrayContent(new byte[CalDavCalendarSource.MaxResponseBytes + 1])
            }));

        await Assert.ThrowsAsync<InvalidOperationException>(() => source.FetchAsync(
            "https://cal.example.test/",
            "alice",
            "secret",
            Range,
            CancellationToken.None));
    }

    [Fact]
    public async Task Fetch_RejectsNonHttpsUrl()
    {
        var source = new CalDavCalendarSource(new SystemClock(), new RecordingHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)));

        await Assert.ThrowsAsync<ArgumentException>(() => source.FetchAsync(
            "http://cal.example.test/",
            "alice",
            "secret",
            Range,
            CancellationToken.None));
    }

    [Fact]
    public async Task Fetch_ThrowsOnServerErrorWithoutExposingBody()
    {
        var source = new CalDavCalendarSource(new SystemClock(), new RecordingHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("sensitive server detail")
            }));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => source.FetchAsync(
            "https://cal.example.test/",
            "alice",
            "secret",
            Range,
            CancellationToken.None));
        Assert.DoesNotContain("sensitive server detail", error.Message, StringComparison.Ordinal);
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }

        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            LastRequest = request;
            LastBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return respond(request);
        }
    }

    private const string Multistatus = """
        <?xml version="1.0" encoding="utf-8"?>
        <d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
          <d:response>
            <d:href>/calendars/user/event-1.ics</d:href>
            <d:propstat>
              <d:prop>
                <d:getetag>"1"</d:getetag>
                <c:calendar-data>BEGIN:VCALENDAR
        VERSION:2.0
        BEGIN:VEVENT
        UID:evt-dav-1
        DTSTART:20261211T090000Z
        DTEND:20261211T100000Z
        SUMMARY:团队同步
        END:VEVENT
        END:VCALENDAR</c:calendar-data>
              </d:prop>
              <d:status>HTTP/1.1 200 OK</d:status>
            </d:propstat>
          </d:response>
        </d:multistatus>
        """;
}
