using System.Collections;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;

namespace AiAssistant.Summarization;

/// <summary>
/// A single slot in the deterministic timeline. Every active slot is emitted, so the report covers
/// the whole day/week without gaps; slots with no activity are simply absent. <see cref="Samples"/>
/// holds at most three deterministic representatives (longest, earliest and latest event) so a
/// timeline row can carry the actual window title instead of only an application name.
/// </summary>
public sealed record TimelineSlot(
    DateOnly Date,
    int SlotIndex,
    int SlotMinutes,
    int ActiveMinutes,
    IReadOnlyDictionary<string, int> AppCounts,
    IReadOnlyList<ActivityEvent> Samples)
{
    public TimeOnly Start => TimeOnly.MinValue.AddMinutes(SlotIndex * SlotMinutes);

    /// <summary>Application with the most events in this slot; ties break on name for determinism.</summary>
    public string DominantApp => AppCounts
        .OrderByDescending(pair => pair.Value)
        .ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
        .Select(pair => pair.Key)
        .FirstOrDefault() ?? string.Empty;
}

/// <summary>
/// The complete deterministic aggregate used to drive report statistics, the timeline and the model
/// summary prompt. All counters are computed over the full event set, never a truncated prefix, and
/// every selection is deterministic so regenerating the same day yields the same report skeleton.
/// </summary>
public sealed record LongestAppBlock(string AppName, DateOnly Date, int Minutes);

public sealed record ActivityDigest(
    int EventCount,
    IReadOnlyDictionary<DateOnly, int> EventCountByDay,
    IReadOnlyDictionary<DateOnly, int> ActiveMinutesByDay,
    IReadOnlyDictionary<string, int> AppCounts,
    IReadOnlyDictionary<DateOnly, IReadOnlyDictionary<string, int>> AppCountsByDay,
    IReadOnlyList<TimelineSlot> TimelineSlots,
    IReadOnlyList<ActivityEvent> RepresentativeEvents,
    IReadOnlyDictionary<int, int> EventCountByLocalHour,
    int ContextSwitchCount,
    IReadOnlyDictionary<string, LongestAppBlock> LongestBlocksByApp,
    IReadOnlyList<HourlyActivityStat> HourlyActivity,
    IReadOnlyList<AppTransitionStat> AppTransitions)
{
    public int TotalActiveMinutes => ActiveMinutesByDay.Values.Sum();
}

/// <summary>
/// Deterministic, order-independent, streaming aggregation over the full event set. EventCount and
/// app counts include every captured event (matching the legacy stats), while active minutes,
/// timeline slots and representative samples exclude <see cref="SourceKind.SystemControl"/> events
/// (matching <see cref="ActivitySegmenter"/>).
/// </summary>
public sealed class ActivityDigestAggregator
{
    private readonly int _slotMinutes;
    private readonly int _samplesPerSlot;
    private readonly int _representativeLimit;
    private readonly TimeSpan _maxEventDuration;

    private int _eventCount;
    private readonly Dictionary<DateOnly, int> _eventCountByDay = new();
    private readonly Dictionary<string, int> _appCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<DateOnly, Dictionary<string, int>> _appCountsByDay = new();
    private readonly Dictionary<DateOnly, BitArray> _activeMinutes = new();
    private readonly Dictionary<(DateOnly Date, int Slot), SlotAccumulator> _slots = new();
    private readonly Dictionary<int, int> _eventCountByLocalHour = new();
    private readonly Dictionary<(DayOfWeek Weekday, int Hour), (int Count, DateOnly Date)> _hourlyActivity = new();
    private readonly Dictionary<string, Dictionary<string, (int Count, DateOnly Date)>> _appTransitions =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SequencePoint> _sequence = [];

    private sealed record SequencePoint(
        DateTimeOffset AtUtc,
        DateTimeOffset? EndedAtUtc,
        string AppName,
        string Id,
        DateOnly LocalDate);

    public ActivityDigestAggregator(
        int slotMinutes = 60,
        int samplesPerSlot = 3,
        int representativeLimit = 60,
        TimeSpan? maxEventDuration = null)
    {
        _slotMinutes = Math.Clamp(slotMinutes, 1, 1440);
        _samplesPerSlot = Math.Clamp(samplesPerSlot, 1, 20);
        _representativeLimit = Math.Clamp(representativeLimit, 1, 500);
        _maxEventDuration = maxEventDuration ?? TimeSpan.FromHours(2);
    }

    public void Add(ActivityEvent item)
    {
        ArgumentNullException.ThrowIfNull(item);

        _eventCount++;
        Increment(_appCounts, item.AppName);

        var day = item.Timestamp.LocalDate;
        Increment(_eventCountByDay, day);
        Increment(GetDayAppCounts(day), item.AppName);

        if (item.Source == SourceKind.SystemControl)
        {
            return;
        }

        var localHour = item.Timestamp.OccurredAtUtc
            .ToOffset(TimeSpan.FromMinutes(item.Timestamp.UtcOffsetMinutes))
            .Hour;
        Increment(_eventCountByLocalHour, localHour);
        var localDate = item.Timestamp.LocalDate;
        var hourlyKey = (localDate.DayOfWeek, localHour);
        if (_hourlyActivity.TryGetValue(hourlyKey, out var hourly))
        {
            _hourlyActivity[hourlyKey] = (
                hourly.Count + 1,
                localDate > hourly.Date ? localDate : hourly.Date);
        }
        else
        {
            _hourlyActivity[hourlyKey] = (1, localDate);
        }

        _sequence.Add(new SequencePoint(
            item.Timestamp.OccurredAtUtc,
            item.EndedAtUtc,
            item.AppName,
            item.Id,
            item.Timestamp.LocalDate));

        MarkActiveMinutes(item);
        AddToSlot(item);
    }

    public ActivityDigest Build()
    {
        var minutesByDay = new Dictionary<DateOnly, int>(_activeMinutes.Count);
        foreach (var (day, bits) in _activeMinutes)
        {
            var active = 0;
            for (var i = 0; i < bits.Length; i++)
            {
                if (bits[i])
                {
                    active++;
                }
            }

            minutesByDay[day] = active;
        }

        var timeline = _slots
            .OrderBy(pair => pair.Key.Date)
            .ThenBy(pair => pair.Key.Slot)
            .Select(pair => pair.Value.ToSlot(
                pair.Key.Date,
                _slotMinutes,
                CountActiveMinutes(pair.Key.Date, pair.Key.Slot)))
            .ToArray();

        var appCountsByDay = _appCountsByDay.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyDictionary<string, int>)new Dictionary<string, int>(pair.Value, StringComparer.OrdinalIgnoreCase));

        // Representative events are drawn from the per-slot samples: evenly spread over the day,
        // chronological and reproducible, unlike the previous uniform random reservoir.
        var samplePool = timeline
            .SelectMany(slot => slot.Samples)
            .OrderBy(item => item.Timestamp.OccurredAtUtc)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .ToArray();

        var (contextSwitches, longestBlocks) = AnalyzeSequence();
        var hourly = _hourlyActivity
            .OrderBy(pair => pair.Key.Weekday)
            .ThenBy(pair => pair.Key.Hour)
            .Select(pair => new HourlyActivityStat(
                pair.Key.Weekday,
                pair.Key.Hour,
                pair.Value.Count,
                pair.Value.Date))
            .ToArray();
        var transitions = _appTransitions
            .SelectMany(pair => pair.Value.Select(target => new AppTransitionStat(
                pair.Key,
                target.Key,
                target.Value.Count,
                target.Value.Date)))
            .OrderByDescending(item => item.Count)
            .ThenBy(item => item.FromApp, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.ToApp, StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .ToArray();

        return new ActivityDigest(
            _eventCount,
            new Dictionary<DateOnly, int>(_eventCountByDay),
            minutesByDay,
            new Dictionary<string, int>(_appCounts, StringComparer.OrdinalIgnoreCase),
            appCountsByDay,
            timeline,
            Downsample(samplePool, _representativeLimit),
            new Dictionary<int, int>(_eventCountByLocalHour),
            contextSwitches,
            longestBlocks,
            hourly,
            transitions);
    }

    private (int ContextSwitches, IReadOnlyDictionary<string, LongestAppBlock> LongestBlocks) AnalyzeSequence()
    {
        var switches = 0;
        var blocks = new Dictionary<string, LongestAppBlock>(StringComparer.OrdinalIgnoreCase);
        SequencePoint? previous = null;
        SequencePoint? blockStart = null;
        DateTimeOffset blockEnd = default;

        void CloseBlock()
        {
            if (blockStart is null)
            {
                return;
            }

            var minutes = Math.Max(1, (int)Math.Round((blockEnd - blockStart.AtUtc).TotalMinutes));
            if (!blocks.TryGetValue(blockStart.AppName, out var existing) || minutes > existing.Minutes)
            {
                blocks[blockStart.AppName] = new LongestAppBlock(
                    blockStart.AppName,
                    blockStart.LocalDate,
                    minutes);
            }

            blockStart = null;
        }

        foreach (var point in _sequence
                     .OrderBy(item => item.AtUtc)
                     .ThenBy(item => item.Id, StringComparer.Ordinal))
        {
            var end = SafeEnd(point);
            if (blockStart is not null &&
                (!string.Equals(blockStart.AppName, point.AppName, StringComparison.OrdinalIgnoreCase) ||
                 point.AtUtc - blockEnd > TimeSpan.FromMinutes(5)))
            {
                CloseBlock();
            }

            if (blockStart is null)
            {
                blockStart = point;
                blockEnd = end;
            }
            else
            {
                blockEnd = end > blockEnd ? end : blockEnd;
            }

            if (previous is not null &&
                !string.Equals(previous.AppName, point.AppName, StringComparison.OrdinalIgnoreCase) &&
                point.AtUtc - SafeEnd(previous) <= TimeSpan.FromMinutes(30))
            {
                switches++;
                RecordTransition(previous.AppName, point.AppName, point.LocalDate);
            }

            previous = point;
        }

        CloseBlock();
        return (switches, blocks);
    }

    private void RecordTransition(string fromApp, string toApp, DateOnly date)
    {
        if (!_appTransitions.TryGetValue(fromApp, out var targets))
        {
            targets = new Dictionary<string, (int Count, DateOnly Date)>(StringComparer.OrdinalIgnoreCase);
            _appTransitions[fromApp] = targets;
        }

        if (targets.TryGetValue(toApp, out var existing))
        {
            targets[toApp] = (existing.Count + 1, date > existing.Date ? date : existing.Date);
        }
        else
        {
            targets[toApp] = (1, date);
        }
    }

    private DateTimeOffset SafeEnd(SequencePoint point)
    {
        var end = point.EndedAtUtc ?? point.AtUtc;
        if (end < point.AtUtc)
        {
            return point.AtUtc;
        }

        return end - point.AtUtc > _maxEventDuration ? point.AtUtc + _maxEventDuration : end;
    }

    private int CountActiveMinutes(DateOnly date, int slotIndex)
    {
        if (!_activeMinutes.TryGetValue(date, out var bits))
        {
            return 0;
        }

        var from = Math.Clamp(slotIndex * _slotMinutes, 0, 1439);
        var to = Math.Clamp(from + _slotMinutes, from, 1440);
        var active = 0;
        for (var minute = from; minute < to; minute++)
        {
            if (bits[minute])
            {
                active++;
            }
        }

        return active;
    }

    private static ActivityEvent[] Downsample(ActivityEvent[] items, int limit)
    {
        if (items.Length <= limit)
        {
            return items;
        }

        var picked = new ActivityEvent[limit];
        var step = (double)items.Length / limit;
        for (var i = 0; i < limit; i++)
        {
            picked[i] = items[Math.Min(items.Length - 1, (int)(i * step))];
        }

        return picked;
    }

    private Dictionary<string, int> GetDayAppCounts(DateOnly day)
    {
        if (!_appCountsByDay.TryGetValue(day, out var counts))
        {
            counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            _appCountsByDay[day] = counts;
        }

        return counts;
    }

    private void MarkActiveMinutes(ActivityEvent item)
    {
        var offset = TimeSpan.FromMinutes(item.Timestamp.UtcOffsetMinutes);
        var startLocal = item.Timestamp.OccurredAtUtc.ToOffset(offset).DateTime;
        var endLocal = (item.EndedAtUtc ?? item.Timestamp.OccurredAtUtc).ToOffset(offset).DateTime;
        if (endLocal <= startLocal)
        {
            endLocal = startLocal;
        }

        if (endLocal - startLocal > _maxEventDuration)
        {
            endLocal = startLocal.Add(_maxEventDuration);
        }

        // Each event contributes at least one active minute; longer spans spill across midnight.
        var totalSpanMinutes = Math.Max(1, (int)Math.Ceiling((endLocal - startLocal).TotalMinutes));
        var day = DateOnly.FromDateTime(startLocal.Date);
        var minuteOfDay = startLocal.Hour * 60 + startLocal.Minute;
        var remaining = totalSpanMinutes;
        while (remaining > 0)
        {
            var bits = GetMinuteBits(day);
            var toMark = Math.Min(remaining, 1440 - minuteOfDay);
            MarkRange(bits, minuteOfDay, minuteOfDay + toMark - 1);
            remaining -= toMark;
            day = day.AddDays(1);
            minuteOfDay = 0;
        }
    }

    private void AddToSlot(ActivityEvent item)
    {
        var offset = TimeSpan.FromMinutes(item.Timestamp.UtcOffsetMinutes);
        var local = item.Timestamp.OccurredAtUtc.ToOffset(offset).DateTime;
        var slotIndex = (int)(local.TimeOfDay.TotalMinutes / _slotMinutes);
        var key = (DateOnly.FromDateTime(local.Date), slotIndex);
        if (!_slots.TryGetValue(key, out var accumulator))
        {
            accumulator = new SlotAccumulator(slotIndex, _samplesPerSlot);
            _slots[key] = accumulator;
        }

        accumulator.Add(item);
    }

    private BitArray GetMinuteBits(DateOnly day)
    {
        if (!_activeMinutes.TryGetValue(day, out var bits))
        {
            bits = new BitArray(1440);
            _activeMinutes[day] = bits;
        }

        return bits;
    }

    private static void MarkRange(BitArray bits, int start, int end)
    {
        var from = Math.Clamp(start, 0, 1439);
        var to = Math.Clamp(end, from, 1439);
        for (var minute = from; minute <= to; minute++)
        {
            bits[minute] = true;
        }
    }

    private static void Increment(Dictionary<string, int> counts, string key) =>
        counts[key] = counts.GetValueOrDefault(key) + 1;

    private static void Increment(Dictionary<DateOnly, int> counts, DateOnly key) =>
        counts[key] = counts.GetValueOrDefault(key) + 1;

    private static void Increment(Dictionary<int, int> counts, int key) =>
        counts[key] = counts.GetValueOrDefault(key) + 1;

    private static int CompareEvents(ActivityEvent left, ActivityEvent right)
    {
        var byTime = left.Timestamp.OccurredAtUtc.CompareTo(right.Timestamp.OccurredAtUtc);
        return byTime != 0 ? byTime : string.CompareOrdinal(left.Id, right.Id);
    }

    private static TimeSpan DurationOf(ActivityEvent item) =>
        item.EndedAtUtc is { } ended && ended > item.Timestamp.OccurredAtUtc
            ? ended - item.Timestamp.OccurredAtUtc
            : TimeSpan.Zero;

    private sealed class SlotAccumulator(int slotIndex, int samplesPerSlot)
    {
        private readonly Dictionary<string, int> _appCounts = new(StringComparer.OrdinalIgnoreCase);
        private ActivityEvent? _earliest;
        private ActivityEvent? _latest;
        private ActivityEvent? _longest;

        public void Add(ActivityEvent item)
        {
            Increment(_appCounts, item.AppName);
            if (_earliest is null || CompareEvents(item, _earliest) < 0)
            {
                _earliest = item;
            }

            if (_latest is null || CompareEvents(item, _latest) > 0)
            {
                _latest = item;
            }

            if (_longest is null || IsBetterRepresentative(item, _longest))
            {
                _longest = item;
            }
        }

        public TimelineSlot ToSlot(DateOnly date, int slotMinutes, int activeMinutes) =>
            new(
                date,
                slotIndex,
                slotMinutes,
                activeMinutes,
                new Dictionary<string, int>(_appCounts, StringComparer.OrdinalIgnoreCase),
                SelectSamples());

        /// <summary>
        /// Picks the slot's most representative events in importance order (longest first) and then
        /// sorts them by time for display. Deterministic: the same event set always yields the same
        /// samples, which the previous random reservoir did not guarantee.
        /// </summary>
        private ActivityEvent[] SelectSamples()
        {
            var picked = new List<ActivityEvent>(Math.Min(samplesPerSlot, 3));
            foreach (var candidate in new[] { _longest, _earliest, _latest })
            {
                if (picked.Count >= samplesPerSlot)
                {
                    break;
                }

                if (candidate is not null &&
                    !picked.Exists(existing => string.Equals(existing.Id, candidate.Id, StringComparison.Ordinal)))
                {
                    picked.Add(candidate);
                }
            }

            return picked
                .OrderBy(item => item.Timestamp.OccurredAtUtc)
                .ThenBy(item => item.Id, StringComparer.Ordinal)
                .ToArray();
        }

        private static bool IsBetterRepresentative(ActivityEvent candidate, ActivityEvent current)
        {
            var candidateDuration = DurationOf(candidate);
            var currentDuration = DurationOf(current);
            return candidateDuration > currentDuration ||
                   (candidateDuration == currentDuration && CompareEvents(candidate, current) < 0);
        }
    }
}
