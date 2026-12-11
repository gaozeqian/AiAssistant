using AiAssistant.Application.Ports;
using AiAssistant.Application.UseCases;
using AiAssistant.Core.Domain;

namespace AiAssistant.Application.Tests;

[Trait("Category", "Unit")]
public sealed class IcsCalendarParserTests
{
    private static readonly DateTimeOffset SyncedAt = new(2026, 12, 11, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Parser_ReadsUtcEventTextEscapingAndFolding()
    {
        var parsed = Parse(
            """
            BEGIN:VEVENT
            UID:evt-1
            DTSTART:20261211T090000Z
            DTEND:20261211T100000Z
            SUMMARY:架构评审\, 第二会议室
            LOCATION:线上
            END:VEVENT
            """,
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 11));

        var item = Assert.Single(parsed.Events);
        Assert.Equal("架构评审, 第二会议室", item.Summary);
        Assert.Equal("线上", item.Location);
        Assert.False(item.AllDay);
        Assert.Equal(new DateTimeOffset(2026, 12, 11, 9, 0, 0, TimeSpan.Zero), item.StartUtc);
        Assert.Equal(new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero), item.EndUtc);
        Assert.Equal(new DateOnly(2026, 12, 11), item.LocalDate);
        Assert.Equal(CalendarSourceKind.IcsFile, item.Source);
    }

    [Fact]
    public void Parser_UnfoldsContinuationLines()
    {
        var parsed = Parse(
            "BEGIN:VEVENT\r\n" +
            "UID:evt-fold\r\n" +
            "DTSTART:20261211T090000Z\r\n" +
            "SUMMARY:项目周会\r\n" +
            " 暨发布\r\n" +
            "END:VEVENT\r\n",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 11));

        Assert.Equal("项目周会暨发布", Assert.Single(parsed.Events).Summary);
    }

    [Fact]
    public void Parser_HandlesAllDayAndDuration()
    {
        var parsed = Parse(
            """
            BEGIN:VEVENT
            UID:all-day
            DTSTART;VALUE=DATE:20261212
            DTEND;VALUE=DATE:20261213
            SUMMARY:全天活动
            END:VEVENT
            BEGIN:VEVENT
            UID:duration
            DTSTART:20261212T140000Z
            DURATION:PT1H30M
            SUMMARY:带时长
            END:VEVENT
            """,
            new DateOnly(2026, 12, 12),
            new DateOnly(2026, 12, 12));

        Assert.Equal(2, parsed.Events.Count);
        var allDay = Assert.Single(parsed.Events, item => item.Uid == "all-day");
        Assert.True(allDay.AllDay);
        Assert.Equal(new DateOnly(2026, 12, 12), allDay.LocalDate);
        Assert.Equal(new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.Zero), allDay.EndUtc);

        var timed = Assert.Single(parsed.Events, item => item.Uid == "duration");
        Assert.Equal(
            new DateTimeOffset(2026, 12, 12, 15, 30, 0, TimeSpan.Zero),
            timed.EndUtc);
    }

    [Fact]
    public void Parser_ResolvesTzidWallTime()
    {
        var zone = TimeZoneInfo.Local;
        var parsed = Parse(
            $"""
            BEGIN:VEVENT
            UID:tz
            DTSTART;TZID={zone.Id}:20261211T090000
            DTEND;TZID={zone.Id}:20261211T100000
            SUMMARY:本地时区会议
            END:VEVENT
            """,
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 11),
            zone);

        var item = Assert.Single(parsed.Events);
        var expected = TimeZoneInfo.ConvertTimeToUtc(
            new DateTime(2026, 12, 11, 9, 0, 0, DateTimeKind.Unspecified),
            zone);
        Assert.Equal(expected, item.StartUtc.UtcDateTime);
    }

    [Fact]
    public void Parser_ExpandsWeeklyByDayCount()
    {
        var parsed = Parse(
            """
            BEGIN:VEVENT
            UID:weekly
            DTSTART:20261207T090000Z
            DTEND:20261207T093000Z
            RRULE:FREQ=WEEKLY;BYDAY=MO,WE;COUNT=3
            SUMMARY:站会
            END:VEVENT
            """,
            new DateOnly(2026, 12, 7),
            new DateOnly(2026, 12, 20));

        var starts = parsed.Events.Select(item => item.StartUtc).ToArray();
        Assert.Equal(
            [
                new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2026, 12, 9, 9, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.Zero)
            ],
            starts);
        Assert.All(parsed.Events, item => Assert.NotNull(item.RecurrenceId));
    }

    [Fact]
    public void Parser_HonorsUntilAndExdate()
    {
        var parsed = Parse(
            """
            BEGIN:VEVENT
            UID:daily
            DTSTART:20261207T090000Z
            DTEND:20261207T093000Z
            RRULE:FREQ=DAILY;UNTIL=20261209T090000Z
            EXDATE:20261208T090000Z
            SUMMARY:每日检查
            END:VEVENT
            """,
            new DateOnly(2026, 12, 7),
            new DateOnly(2026, 12, 12));

        Assert.Equal(2, parsed.Events.Count);
        Assert.DoesNotContain(
            parsed.Events,
            item => item.StartUtc.Day == 8);
    }

    [Fact]
    public void Parser_AppliesRecurrenceIdOverride()
    {
        var parsed = Parse(
            """
            BEGIN:VEVENT
            UID:standup
            DTSTART:20261207T090000Z
            DTEND:20261207T093000Z
            RRULE:FREQ=DAILY;COUNT=3
            SUMMARY:每日站会
            END:VEVENT
            BEGIN:VEVENT
            UID:standup
            RECURRENCE-ID:20261208T090000Z
            DTSTART:20261208T100000Z
            DTEND:20261208T103000Z
            SUMMARY:延后的站会
            END:VEVENT
            """,
            new DateOnly(2026, 12, 7),
            new DateOnly(2026, 12, 10));

        Assert.Equal(3, parsed.Events.Count);
        var moved = Assert.Single(parsed.Events, item => item.StartUtc.Hour == 10);
        Assert.Equal("延后的站会", moved.Summary);
        Assert.NotNull(moved.RecurrenceId);
        Assert.Equal(2, parsed.Events.Count(item => item.StartUtc.Hour == 9));
    }

    [Fact]
    public void Parser_AnchorsWeeklyByDayOnWeekStart()
    {
        var parsed = Parse(
            """
            BEGIN:VEVENT
            UID:wkst
            DTSTART:20260107T090000Z
            DTEND:20260107T093000Z
            RRULE:FREQ=WEEKLY;INTERVAL=2;BYDAY=MO,FR
            SUMMARY:双周同步
            END:VEVENT
            """,
            new DateOnly(2026, 1, 5),
            new DateOnly(2026, 1, 25));

        Assert.Equal(
            [
                new DateTimeOffset(2026, 1, 9, 9, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2026, 1, 19, 9, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2026, 1, 23, 9, 0, 0, TimeSpan.Zero)
            ],
            parsed.Events.Select(item => item.StartUtc).ToArray());
    }

    [Fact]
    public void Parser_CountsRdateAsUnsupportedInsteadOfSilentlyDroppingIt()
    {
        var parsed = Parse(
            """
            BEGIN:VEVENT
            UID:rdate
            DTSTART:20261211T090000Z
            DTEND:20261211T100000Z
            RDATE:20261212T090000Z
            SUMMARY:额外日期
            END:VEVENT
            """,
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 12));

        Assert.Single(parsed.Events);
        Assert.Equal(1, parsed.UnsupportedRecurrenceCount);
    }

    [Fact]
    public void Parser_FastForwardsCountBoundedDailySeriesIntoTheWindow()
    {
        var parsed = Parse(
            """
            BEGIN:VEVENT
            UID:long-daily
            DTSTART:20251001T090000Z
            DTEND:20251001T093000Z
            RRULE:FREQ=DAILY;COUNT=450
            SUMMARY:长期每日站会
            END:VEVENT
            """,
            new DateOnly(2026, 11, 27),
            new DateOnly(2026, 12, 3));

        Assert.Equal(7, parsed.Events.Count);
        Assert.Equal(
            new DateTimeOffset(2026, 11, 27, 9, 0, 0, TimeSpan.Zero),
            parsed.Events[0].StartUtc);
        Assert.Equal(0, parsed.UnsupportedRecurrenceCount);
    }

    [Fact]
    public void Parser_CountsUnsupportedRecurrenceAndKeepsMaster()
    {
        var parsed = Parse(
            """
            BEGIN:VEVENT
            UID:yearly
            DTSTART:20261211T090000Z
            DTEND:20261211T100000Z
            RRULE:FREQ=YEARLY
            SUMMARY:年度活动
            END:VEVENT
            """,
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 11));

        Assert.Equal(1, parsed.UnsupportedRecurrenceCount);
        Assert.Single(parsed.Events);
    }

    [Fact]
    public void Parser_FiltersEventsOutsideRange()
    {
        var parsed = Parse(
            """
            BEGIN:VEVENT
            UID:far
            DTSTART:20261220T090000Z
            DTEND:20261220T100000Z
            SUMMARY:很远的会议
            END:VEVENT
            """,
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 12));

        Assert.Empty(parsed.Events);
    }

    private static IcsParseResult Parse(
        string body,
        DateOnly fromDate,
        DateOnly toDate,
        TimeZoneInfo? zone = null) =>
        IcsCalendarParser.Parse(
            "BEGIN:VCALENDAR\r\nVERSION:2.0\r\n" + body + "\r\nEND:VCALENDAR\r\n",
            CalendarSourceKind.IcsFile,
            new CalendarSyncRange(fromDate, toDate),
            zone ?? TimeZoneInfo.Utc,
            SyncedAt);
}
