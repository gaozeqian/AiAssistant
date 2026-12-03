using System.Globalization;
using System.Text;
using AiAssistant.Core.Domain;

namespace AiAssistant.Summarization;

/// <summary>Timeline row origin, ordered from most to least trusted.</summary>
internal enum TimelineRowKind
{
    /// <summary>A model summary of one deterministic work segment (has a real time range).</summary>
    Segment = 0,

    /// <summary>An entry returned by the report model; enriched with the slot's evidence.</summary>
    Model = 1,

    /// <summary>A deterministic hourly slot entry; fills the gaps the model left uncovered.</summary>
    Slot = 2
}

/// <summary>One timeline row before it is rendered as a <see cref="ReportTimelineItem"/>.</summary>
internal sealed record TimelineRow(
    DateOnly Date,
    int StartMinute,
    int EndMinute,
    TimelineRowKind Kind,
    string Text)
{
    public TimeOnly Start => TimeOnly.MinValue.AddMinutes(StartMinute);

    public TimeOnly End => TimeOnly.MinValue.AddMinutes(Math.Min(EndMinute, 1439));
}

/// <summary>
/// Builds the report timeline. Slot rows always carry the dominant application, the most
/// representative window title and the active duration, so a timeline answers "what did I do"
/// instead of only listing application names. Semantic rows (segment summaries and the model's own
/// timeline) take precedence; deterministic rows only fill the hours nobody described.
/// </summary>
internal static class ReportTimelineBuilder
{
    private const int MaxEvidenceLength = 48;

    /// <summary>Deterministic slot rows for every day in the digest, in chronological order.</summary>
    public static IReadOnlyList<TimelineRow> BuildSlotRows(ActivityDigest digest)
    {
        ArgumentNullException.ThrowIfNull(digest);
        return digest.TimelineSlots
            .Select(BuildSlotRow)
            .ToArray();
    }

    /// <summary>
    /// Merges semantic rows, the model timeline and deterministic slot rows into one chronological
    /// timeline. Overlapping rows are resolved by trust: segment summary, then model entry, then slot.
    /// </summary>
    public static IReadOnlyList<TimelineRow> Compose(
        ActivityDigest digest,
        DateOnly date,
        IReadOnlyList<TimelineRow> semanticRows,
        IReadOnlyList<ReportTimelineItem>? modelTimeline,
        int slotMinutes)
    {
        ArgumentNullException.ThrowIfNull(digest);
        ArgumentNullException.ThrowIfNull(semanticRows);

        var slotMinutesClamped = Math.Clamp(slotMinutes, 1, 1440);
        var slots = IndexSlots(digest, date);
        var accepted = new List<TimelineRow>(semanticRows);

        foreach (var item in modelTimeline ?? [])
        {
            if (!TryParseStartMinute(item.Time, out var startMinute))
            {
                continue;
            }

            var activity = TrimTrailingPunctuation(NormalizeText(item.Activity) ?? string.Empty);
            if (activity.Length == 0)
            {
                continue;
            }

            var slot = slots.TryGetValue(startMinute / slotMinutesClamped, out var found) ? found : null;
            var candidate = new TimelineRow(
                date,
                startMinute,
                Math.Min(1440, startMinute + slotMinutesClamped),
                TimelineRowKind.Model,
                BuildModelText(activity, slot));
            if (!Overlaps(accepted, candidate))
            {
                accepted.Add(candidate);
            }
        }

        foreach (var slot in digest.TimelineSlots.Where(item => item.Date == date))
        {
            var row = BuildSlotRow(slot);
            if (!Overlaps(accepted, row))
            {
                accepted.Add(row);
            }
        }

        return accepted
            .OrderBy(row => row.StartMinute)
            .ThenBy(row => row.EndMinute)
            .ThenBy(row => row.Text, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>Application, title and duration evidence for one slot, e.g. <c>VS Code · Main.cs</c>.</summary>
    public static string FormatEvidence(TimelineSlot slot)
    {
        ArgumentNullException.ThrowIfNull(slot);
        return FormatEvidence(slot.AppCounts, slot.Samples);
    }

    /// <summary>Same evidence for an arbitrary event block (used by segment summaries).</summary>
    public static string FormatEvidence(
        IReadOnlyDictionary<string, int> appCounts,
        IReadOnlyList<ActivityEvent> samples)
    {
        ArgumentNullException.ThrowIfNull(appCounts);
        ArgumentNullException.ThrowIfNull(samples);
        var dominant = appCounts
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => pair.Key)
            .FirstOrDefault();
        if (string.IsNullOrEmpty(dominant))
        {
            return string.Empty;
        }

        var extra = appCounts.Count - 1;
        var app = extra > 0 ? $"{dominant} +{extra}" : dominant;
        var title = PickTitle(samples, dominant);
        return title is null ? app : $"{app} · {title}";
    }

    public static IReadOnlyList<ReportTimelineItem> ToItems(IReadOnlyList<TimelineRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return rows
            .Select(row => new ReportTimelineItem
            {
                Time = FormatTime(row),
                Activity = row.Text
            })
            .ToArray();
    }

    public static string FormatTime(TimelineRow row) =>
        row.Kind == TimelineRowKind.Segment
            ? $"{row.Start:HH:mm}–{row.End:HH:mm}"
            : row.Start.ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>Collapses whitespace, drops control characters and truncates to one readable line.</summary>
    public static string? NormalizeText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var builder = new StringBuilder(value.Length);
        var previousWasSpace = false;
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                if (!previousWasSpace && builder.Length > 0)
                {
                    builder.Append(' ');
                }

                previousWasSpace = true;
                continue;
            }

            builder.Append(ch);
            previousWasSpace = false;
        }

        var text = builder.ToString().Trim();
        if (text.Length == 0)
        {
            return null;
        }

        return text.Length <= MaxEvidenceLength ? text : text[..MaxEvidenceLength] + "…";
    }

    public static string TrimTrailingPunctuation(string text) => text.TrimEnd('。', '．', '.', '；', ';', '，', ',', '、', ' ');

    private static Dictionary<int, TimelineSlot> IndexSlots(ActivityDigest digest, DateOnly date)
    {
        var slots = new Dictionary<int, TimelineSlot>();
        foreach (var slot in digest.TimelineSlots)
        {
            if (slot.Date == date)
            {
                slots[slot.SlotIndex] = slot;
            }
        }

        return slots;
    }

    private static TimelineRow BuildSlotRow(TimelineSlot slot) =>
        new(
            slot.Date,
            slot.SlotIndex * slot.SlotMinutes,
            Math.Min(1440, (slot.SlotIndex + 1) * slot.SlotMinutes),
            TimelineRowKind.Slot,
            BuildSlotText(slot));

    private static string BuildSlotText(TimelineSlot slot)
    {
        var evidence = FormatEvidence(slot);
        if (evidence.Length == 0)
        {
            return slot.ActiveMinutes > 0 ? $"活动 {slot.ActiveMinutes} 分钟" : "活动记录";
        }

        return slot.ActiveMinutes > 0 ? $"{evidence}（{slot.ActiveMinutes} 分钟）" : evidence;
    }

    private static string BuildModelText(string activity, TimelineSlot? slot)
    {
        if (slot is null)
        {
            return activity;
        }

        var evidence = FormatEvidence(slot);
        if (evidence.Length == 0)
        {
            return activity;
        }

        return slot.ActiveMinutes > 0
            ? $"{activity}（{evidence}，{slot.ActiveMinutes} 分钟）"
            : $"{activity}（{evidence}）";
    }

    /// <summary>Title of the dominant application's longest sample, so the row shows real evidence.</summary>
    private static string? PickTitle(IReadOnlyList<ActivityEvent> samples, string dominant)
    {
        var preferred = samples
            .Where(sample => string.Equals(sample.AppName, dominant, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(SampleDuration)
            .ThenBy(sample => sample.Timestamp.OccurredAtUtc)
            .ThenBy(sample => sample.Id, StringComparer.Ordinal)
            .Select(sample => NormalizeText(sample.Summary) ?? NormalizeText(sample.WindowTitle))
            .FirstOrDefault(text => text is not null);
        if (preferred is not null)
        {
            return preferred;
        }

        return samples
            .OrderBy(sample => sample.Timestamp.OccurredAtUtc)
            .ThenBy(sample => sample.Id, StringComparer.Ordinal)
            .Select(sample => NormalizeText(sample.WindowTitle))
            .FirstOrDefault(text => text is not null);
    }

    private static bool Overlaps(IReadOnlyList<TimelineRow> rows, TimelineRow candidate) =>
        rows.Any(row => row.StartMinute < candidate.EndMinute && candidate.StartMinute < row.EndMinute);

    private static TimeSpan SampleDuration(ActivityEvent item) =>
        item.EndedAtUtc is { } ended && ended > item.Timestamp.OccurredAtUtc
            ? ended - item.Timestamp.OccurredAtUtc
            : TimeSpan.Zero;

    /// <summary>Parses the leading <c>HH:mm</c>; tolerates "9:00" and "09:00-10:00" from small models.</summary>
    private static bool TryParseStartMinute(string? value, out int minute)
    {
        minute = 0;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var text = value.Trim();
        if (text.Length > 5)
        {
            text = text[..5];
        }

        if (!TimeOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return false;
        }

        minute = (parsed.Hour * 60) + parsed.Minute;
        return true;
    }
}
