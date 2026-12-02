using System.Collections;
using AiAssistant.Core.Domain;

namespace AiAssistant.Summarization;

/// <summary>
/// A single slot in the deterministic timeline. Every active slot is emitted, so the report covers
/// the whole day/week without gaps; slots with no activity are simply absent.
/// </summary>
public sealed record TimelineSlot(
    DateOnly Date,
    int SlotIndex,
    int SlotMinutes,
    IReadOnlyDictionary<string, int> AppCounts,
    IReadOnlyList<ActivityEvent> Samples)
{
    public TimeOnly Start => TimeOnly.MinValue.AddMinutes(SlotIndex * SlotMinutes);
}

/// <summary>
/// The complete deterministic aggregate used to drive report statistics, the timeline and the model
/// summary prompt. All counters are computed over the full event set, never a truncated prefix.
/// </summary>
public sealed record ActivityDigest(
    int EventCount,
    IReadOnlyDictionary<DateOnly, int> EventCountByDay,
    IReadOnlyDictionary<DateOnly, int> ActiveMinutesByDay,
    IReadOnlyDictionary<string, int> AppCounts,
    IReadOnlyDictionary<DateOnly, IReadOnlyDictionary<string, int>> AppCountsByDay,
    IReadOnlyList<TimelineSlot> TimelineSlots,
    IReadOnlyList<ActivityEvent> RepresentativeEvents)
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
    private readonly List<ActivityEvent> _representativeReservoir = new();
    private int _representativeSeen;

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

        MarkActiveMinutes(item);
        AddToSlot(item);
        SampleRepresentative(item);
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
            .Select(pair => pair.Value.ToSlot(pair.Key.Date, _slotMinutes))
            .ToArray();

        var appCountsByDay = _appCountsByDay.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyDictionary<string, int>)new Dictionary<string, int>(pair.Value, StringComparer.OrdinalIgnoreCase));

        return new ActivityDigest(
            _eventCount,
            new Dictionary<DateOnly, int>(_eventCountByDay),
            minutesByDay,
            new Dictionary<string, int>(_appCounts, StringComparer.OrdinalIgnoreCase),
            appCountsByDay,
            timeline,
            _representativeReservoir.ToArray());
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

    private void SampleRepresentative(ActivityEvent item)
    {
        _representativeSeen++;
        if (_representativeReservoir.Count < _representativeLimit)
        {
            _representativeReservoir.Add(item);
            return;
        }

        var index = Random.Shared.Next(_representativeSeen);
        if (index < _representativeLimit)
        {
            _representativeReservoir[index] = item;
        }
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

    private sealed class SlotAccumulator(int slotIndex, int samplesPerSlot)
    {
        private readonly Dictionary<string, int> _appCounts = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<ActivityEvent> _samples = new();
        private int _seen;

        public void Add(ActivityEvent item)
        {
            Increment(_appCounts, item.AppName);
            _seen++;
            if (_samples.Count < samplesPerSlot)
            {
                _samples.Add(item);
                return;
            }

            var index = Random.Shared.Next(_seen);
            if (index < samplesPerSlot)
            {
                _samples[index] = item;
            }
        }

        public TimelineSlot ToSlot(DateOnly date, int slotMinutes) =>
            new(
                date,
                slotIndex,
                slotMinutes,
                new Dictionary<string, int>(_appCounts, StringComparer.OrdinalIgnoreCase),
                _samples.ToArray());
    }
}
