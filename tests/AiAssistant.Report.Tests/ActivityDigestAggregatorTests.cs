using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using AiAssistant.Summarization;

namespace AiAssistant.Report.Tests;

[Trait("Category", "Unit")]
public sealed class ActivityDigestAggregatorTests
{
    private static ActivityEvent Event(
        string id,
        DateTimeOffset at,
        string app,
        SourceKind source = SourceKind.WindowActivity,
        DateTimeOffset? endedAt = null) =>
        new(
            id,
            OccurredTimestamp.FromInstant(at, TimeZoneInfo.Utc),
            source,
            app,
            "window",
            endedAtUtc: endedAt);

    [Fact]
    public void Aggregator_CountsAllEvents_AndComputesActiveMinutesByMinuteBucket()
    {
        var agg = new ActivityDigestAggregator(slotMinutes: 60);
        var baseUtc = new DateTimeOffset(2026, 11, 20, 1, 0, 0, TimeSpan.Zero);
        agg.Add(Event("e1", baseUtc, "Rider", endedAt: baseUtc.AddMinutes(5)));
        agg.Add(Event("e2", baseUtc.AddMinutes(2), "Rider", endedAt: baseUtc.AddMinutes(8)));
        agg.Add(Event("e3", baseUtc.AddMinutes(30), "Chrome"));

        var digest = agg.Build();

        Assert.Equal(3, digest.EventCount);
        // e1 covers 01:00..01:04, e2 01:02..01:07, e3 01:30 (single minute) => union of 8 + 1.
        Assert.Equal(9, digest.TotalActiveMinutes);
        Assert.Equal(2, digest.AppCounts["Rider"]);
        Assert.Equal(1, digest.AppCounts["Chrome"]);
    }

    [Fact]
    public void Aggregator_CountsSystemControlEvents_ButExcludesThemFromActivity()
    {
        var agg = new ActivityDigestAggregator(slotMinutes: 60);
        var baseUtc = new DateTimeOffset(2026, 11, 20, 1, 0, 0, TimeSpan.Zero);
        agg.Add(Event("e1", baseUtc, "Rider", endedAt: baseUtc.AddMinutes(3)));
        agg.Add(Event("ctrl", baseUtc.AddMinutes(10), "System", SourceKind.SystemControl, baseUtc.AddMinutes(12)));

        var digest = agg.Build();

        Assert.Equal(2, digest.EventCount);                 // SystemControl still counted
        Assert.Equal(1, digest.AppCounts["System"]);        // ...and present in app counts
        Assert.Equal(3, digest.TotalActiveMinutes);         // only e1's three minutes count as active
        Assert.Single(digest.TimelineSlots);                // SystemControl excluded from timeline
    }

    [Fact]
    public void Aggregator_GroupsAppsCaseInsensitively_AndSplitsCountsPerDay()
    {
        var agg = new ActivityDigestAggregator(slotMinutes: 60);
        var day1 = new DateTimeOffset(2026, 11, 20, 1, 0, 0, TimeSpan.Zero);
        var day2 = new DateTimeOffset(2026, 11, 21, 1, 0, 0, TimeSpan.Zero);
        agg.Add(Event("e1", day1, "Rider"));
        agg.Add(Event("e2", day1, "rider"));
        agg.Add(Event("e3", day2, "Chrome"));

        var digest = agg.Build();

        Assert.Equal(2, digest.AppCounts["Rider"]);
        Assert.Equal(1, digest.AppCounts["Chrome"]);
        Assert.Equal(2, digest.EventCountByDay[new DateOnly(2026, 11, 20)]);
        Assert.Equal(1, digest.EventCountByDay[new DateOnly(2026, 11, 21)]);
        Assert.Equal(2, digest.AppCountsByDay[new DateOnly(2026, 11, 20)]["Rider"]);
    }

    [Fact]
    public void Aggregator_BuildsHourlyTimelineSlots_InOrder()
    {
        var agg = new ActivityDigestAggregator(slotMinutes: 60);
        var baseUtc = new DateTimeOffset(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);
        agg.Add(Event("e1", baseUtc, "Rider"));
        agg.Add(Event("e2", baseUtc.AddMinutes(30), "Rider"));
        agg.Add(Event("e3", baseUtc.AddHours(2), "Chrome"));

        var digest = agg.Build();

        Assert.Equal(2, digest.TimelineSlots.Count);
        Assert.Equal(new TimeOnly(9, 0), digest.TimelineSlots[0].Start);
        Assert.Equal(new TimeOnly(11, 0), digest.TimelineSlots[1].Start);
        Assert.Equal(2, digest.TimelineSlots[0].AppCounts["Rider"]);
    }

    [Fact]
    public void Aggregator_SelectsDeterministicSamples_IndependentOfArrivalOrder()
    {
        var start = new DateTimeOffset(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);
        var items = new[]
        {
            Event("e1", start, "Rider", endedAt: start.AddMinutes(20)),
            Event("e2", start.AddMinutes(10), "Chrome"),
            Event("e3", start.AddMinutes(50), "Rider")
        };

        var forward = new ActivityDigestAggregator(slotMinutes: 60);
        foreach (var item in items)
        {
            forward.Add(item);
        }

        var reverse = new ActivityDigestAggregator(slotMinutes: 60);
        foreach (var item in items.Reverse())
        {
            reverse.Add(item);
        }

        var forwardSlot = Assert.Single(forward.Build().TimelineSlots);
        var reverseSlot = Assert.Single(reverse.Build().TimelineSlots);

        // The longest, earliest and latest event are kept, so regenerating a day keeps the same
        // evidence (the previous random reservoir changed the timeline on every run).
        Assert.Equal(new[] { "e1", "e3" }, forwardSlot.Samples.Select(item => item.Id).ToArray());
        Assert.Equal(
            forwardSlot.Samples.Select(item => item.Id).ToArray(),
            reverseSlot.Samples.Select(item => item.Id).ToArray());
        Assert.Equal("Rider", forwardSlot.DominantApp);
        Assert.Equal(21, forwardSlot.ActiveMinutes); // 09:00-09:19 plus e3's single minute
    }

    [Fact]
    public void Aggregator_RepresentativeEvents_AreChronologicalAndBounded()
    {
        var agg = new ActivityDigestAggregator(slotMinutes: 60, representativeLimit: 4);
        var start = new DateTimeOffset(2026, 11, 20, 8, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 12; i++)
        {
            agg.Add(Event($"e{i}", start.AddHours(i), "Rider"));
        }

        var representatives = agg.Build().RepresentativeEvents;

        Assert.Equal(4, representatives.Count);
        Assert.Equal(
            representatives.OrderBy(item => item.Timestamp.OccurredAtUtc).Select(item => item.Id).ToArray(),
            representatives.Select(item => item.Id).ToArray());
    }

    [Fact]
    public void Aggregator_DoesNotTruncate_WhenMoreThanTwentyFourActivityBursts()
    {
        // Regression: the old daily report dropped every segment past 24, losing active minutes and
        // afternoon coverage. The streaming aggregator must count every minute.
        var agg = new ActivityDigestAggregator(slotMinutes: 60);
        var baseUtc = new DateTimeOffset(2026, 11, 20, 0, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 30; i++)
        {
            agg.Add(Event($"e{i}", baseUtc.AddMinutes(i * 30), "App"));
        }

        var digest = agg.Build();

        Assert.Equal(30, digest.EventCount);
        Assert.Equal(30, digest.TotalActiveMinutes);
    }

    [Fact]
    public void Aggregator_BuildsWeekdayHourBuckets_AndDirectedAppTransitions()
    {
        var agg = new ActivityDigestAggregator(slotMinutes: 60);
        var day = new DateTimeOffset(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);
        agg.Add(Event("e1", day, "Rider"));
        agg.Add(Event("e2", day.AddMinutes(10), "Chrome"));
        agg.Add(Event("e3", day.AddMinutes(20), "Chrome"));
        agg.Add(Event("e4", day.AddMinutes(40), "Rider"));

        var digest = agg.Build();

        var fridayNine = Assert.Single(
            digest.HourlyActivity,
            item => item.Weekday == DayOfWeek.Friday && item.Hour == 9);
        Assert.Equal(4, fridayNine.EventCount);
        Assert.Equal(new DateOnly(2026, 11, 20), fridayNine.EvidenceDate);

        Assert.Equal(
            new[]
            {
                ("Chrome", "Rider", 1),
                ("Rider", "Chrome", 1)
            },
            digest.AppTransitions
                .Select(item => (item.FromApp, item.ToApp, item.Count))
                .OrderBy(item => item.Item1, StringComparer.Ordinal)
                .ThenBy(item => item.Item2, StringComparer.Ordinal)
                .ToArray());
    }

    [Fact]
    public void Aggregator_LongEvent_SpillsActiveMinutesAcrossMidnight()
    {
        var agg = new ActivityDigestAggregator(slotMinutes: 60);
        var start = new DateTimeOffset(2026, 11, 20, 23, 50, 0, TimeSpan.Zero);
        agg.Add(Event("e1", start, "Rider", endedAt: start.AddMinutes(20)));

        var digest = agg.Build();

        Assert.Equal(20, digest.TotalActiveMinutes);
        Assert.Equal(10, digest.ActiveMinutesByDay[new DateOnly(2026, 11, 20)]);
        Assert.Equal(10, digest.ActiveMinutesByDay[new DateOnly(2026, 11, 21)]);
    }
}
