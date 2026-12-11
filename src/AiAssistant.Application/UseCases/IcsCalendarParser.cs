using System.Globalization;
using System.Text;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;

namespace AiAssistant.Application.UseCases;

public sealed record IcsParseResult(
    IReadOnlyList<CalendarEvent> Events,
    int UnsupportedRecurrenceCount);

/// <summary>
/// RFC 5545 subset parser for local calendar context: folded lines, text escaping, DATE/DATE-TIME
/// with TZID or UTC, DURATION, EXDATE, RECURRENCE-ID overrides and DAILY/WEEKLY/MONTHLY RRULE with
/// INTERVAL/COUNT/UNTIL and basic BYDAY. Anything beyond that subset is left unexpanded and counted
/// instead of silently inventing occurrences.
/// </summary>
public static class IcsCalendarParser
{
    private const int MaxOccurrencesPerEvent = 10_000;

    public static IcsParseResult Parse(
        string content,
        CalendarSourceKind source,
        CalendarSyncRange range,
        TimeZoneInfo localTimeZone,
        DateTimeOffset syncedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(range);
        ArgumentNullException.ThrowIfNull(localTimeZone);

        var overrides = new Dictionary<(string Uid, long Ticks), VEventProps>();
        var masters = new List<VEventProps>();
        foreach (var lines in ReadComponents(content))
        {
            if (!TryBuildEvent(lines, source, localTimeZone, syncedAtUtc, out var parsed) || parsed is null)
            {
                continue;
            }

            if (parsed.RecurrenceIdInstant is { } recurrenceInstant)
            {
                overrides[(parsed.Uid, recurrenceInstant.UtcTicks)] = parsed;
            }
            else
            {
                masters.Add(parsed);
            }
        }

        var results = new Dictionary<string, CalendarEvent>(StringComparer.Ordinal);
        var unsupported = 0;
        var rangeStartUtc = StartOfLocalDay(range.FromDate, localTimeZone);
        var rangeEndUtc = StartOfLocalDay(range.ToDate.AddDays(1), localTimeZone);

        foreach (var master in masters)
        {
            var expansion = Expand(master, range, rangeStartUtc, rangeEndUtc, localTimeZone, overrides);
            unsupported += expansion.UnsupportedCount;
            foreach (var occurrence in expansion.Events)
            {
                results[occurrence.Key] = occurrence;
            }
        }

        foreach (var exception in overrides.Values)
        {
            var occurrence = ToEvent(exception, localTimeZone);
            if (occurrence.EndUtc >= rangeStartUtc && occurrence.StartUtc <= rangeEndUtc)
            {
                results[occurrence.Key] = occurrence;
            }
        }

        return new IcsParseResult(
            results.Values
                .OrderBy(item => item.StartUtc)
                .ThenBy(item => item.Summary, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            unsupported);
    }

    private sealed record ExpansionResult(List<CalendarEvent> Events, int UnsupportedCount);

    private static ExpansionResult Expand(
        VEventProps master,
        CalendarSyncRange range,
        DateTimeOffset rangeStartUtc,
        DateTimeOffset rangeEndUtc,
        TimeZoneInfo localTimeZone,
        IReadOnlyDictionary<(string Uid, long Ticks), VEventProps> overrides)
    {
        var zone = ResolveZone(master.TimeZoneId, localTimeZone);
        var single = ToEvent(master, localTimeZone);
        var unsupported = master.HasUnsupportedRecurrenceData ? 1 : 0;
        if (master.RRule is null)
        {
            return new ExpansionResult(
                InRange(single, rangeStartUtc, rangeEndUtc) ? [single] : [],
                unsupported);
        }

        var rule = ParseRule(master.RRule, out var supported);
        if (!supported || rule is null)
        {
            // Keep the master occurrence and surface that the series was not expanded.
            return new ExpansionResult(
                InRange(single, rangeStartUtc, rangeEndUtc) ? [single] : [],
                unsupported + 1);
        }

        var wallStart = TimeZoneInfo.ConvertTime(master.StartUtc, zone).DateTime;
        var wallEnd = TimeZoneInfo.ConvertTime(master.EndUtc, zone).DateTime;
        var duration = wallEnd - wallStart;
        if (duration < TimeSpan.Zero)
        {
            duration = TimeSpan.Zero;
        }

        var exDates = master.ExDates.Select(item => item.UtcTicks).ToHashSet();
        var overrideTicks = overrides
            .Where(pair => string.Equals(pair.Key.Uid, master.Uid, StringComparison.Ordinal))
            .Select(pair => pair.Key.Ticks)
            .ToHashSet();

        var events = new List<CalendarEvent>();
        long index;
        long generated;
        if (rule.Count is { } boundedCount)
        {
            var (countedIndex, skipped) = CountedFastForward(rule, wallStart, range.FromDate);
            if (skipped >= boundedCount)
            {
                return new ExpansionResult(events, unsupported);
            }

            index = countedIndex;
            generated = skipped;
        }
        else
        {
            index = FastForward(rule, wallStart, range.FromDate);
            generated = 0;
        }

        var truncated = false;
        while (true)
        {
            if (rule.Count is { } count && generated >= count)
            {
                break;
            }

            if (generated >= MaxOccurrencesPerEvent)
            {
                truncated = true;
                break;
            }

            if (!TryNextWallTime(rule, wallStart, index, out var wall, out var matches))
            {
                break;
            }

            index++;
            if (!matches)
            {
                continue;
            }

            generated++;
            var occurrenceStart = ResolveWallTime(wall, zone);
            var occurrenceEnd = ResolveWallTime(wall + duration, zone);
            if (rule.UntilUtc is { } until && occurrenceStart > until)
            {
                break;
            }

            if (occurrenceStart > rangeEndUtc)
            {
                // Recurrences are monotonic in every supported frequency.
                break;
            }

            if (occurrenceEnd < rangeStartUtc ||
                exDates.Contains(occurrenceStart.UtcTicks) ||
                overrideTicks.Contains(occurrenceStart.UtcTicks))
            {
                continue;
            }

            var localDate = master.AllDay
                ? DateOnly.FromDateTime(wall)
                : DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(occurrenceStart, localTimeZone).DateTime);
            events.Add(new CalendarEvent(
                master.Uid,
                master.Source,
                occurrenceStart,
                occurrenceEnd,
                localDate,
                master.TimeZoneId,
                master.Summary,
                master.Location,
                master.AllDay,
                occurrenceStart.ToString("O", CultureInfo.InvariantCulture),
                master.LastSyncedAtUtc));
        }

        return new ExpansionResult(events, unsupported + (truncated ? 1 : 0));
    }

    private static bool InRange(CalendarEvent item, DateTimeOffset rangeStartUtc, DateTimeOffset rangeEndUtc) =>
        item.EndUtc >= rangeStartUtc && item.StartUtc <= rangeEndUtc;

    /// <summary>
    /// Skips occurrences far outside the requested range without expanding them one by one. Only
    /// safe when COUNT does not constrain the series.
    /// </summary>
    private static long FastForward(RRule rule, DateTime wallStart, DateOnly rangeFrom)
    {
        var rangeWall = rangeFrom.ToDateTime(TimeOnly.MinValue);
        if (rangeWall <= wallStart)
        {
            return 0;
        }

        return rule.Frequency switch
        {
            RecurrenceFrequency.Daily => Math.Max(0, (rangeWall.Date - wallStart.Date).Days / rule.Interval - 1),
            RecurrenceFrequency.Weekly when rule.ByDay.Count == 0 =>
                Math.Max(0, (rangeWall.Date - wallStart.Date).Days / (7 * rule.Interval) - 1),
            RecurrenceFrequency.Weekly =>
                Math.Max(0, (rangeWall.Date - wallStart.Date).Days - 7 * rule.Interval),
            RecurrenceFrequency.Monthly =>
                Math.Max(0, ((rangeWall.Year - wallStart.Year) * 12 + rangeWall.Month - wallStart.Month) / rule.Interval - 1),
            _ => 0
        };
    }

    /// <summary>
    /// Advances one candidate step. <paramref name="matches"/> is false for a skipped day/month;
    /// false return means the series cannot continue.
    /// </summary>
    /// <summary>
    /// Fast-forwards a COUNT-bounded series only where the ordinal is exact (daily and simple
    /// weekly). Monthly/BYDAY series stay at index 0 so COUNT is never miscounted.
    /// </summary>
    private static (long Index, long Skipped) CountedFastForward(
        RRule rule,
        DateTime wallStart,
        DateOnly rangeFrom)
    {
        var rangeWall = rangeFrom.ToDateTime(TimeOnly.MinValue);
        if (rangeWall <= wallStart)
        {
            return (0, 0);
        }

        var days = (rangeWall.Date - wallStart.Date).Days;
        var skipped = rule.Frequency switch
        {
            RecurrenceFrequency.Daily => days / rule.Interval,
            RecurrenceFrequency.Weekly when rule.ByDay.Count == 0 => days / (7 * rule.Interval),
            _ => 0
        };
        return skipped <= 0 ? (0, 0) : (skipped, skipped);
    }

    private static bool TryNextWallTime(RRule rule, DateTime wallStart, long index, out DateTime wall, out bool matches)
    {
        matches = true;
        switch (rule.Frequency)
        {
            case RecurrenceFrequency.Daily:
                wall = wallStart.AddDays(index * rule.Interval);
                return true;
            case RecurrenceFrequency.Weekly when rule.ByDay.Count == 0:
                wall = wallStart.AddDays(index * 7 * rule.Interval);
                return true;
            case RecurrenceFrequency.Weekly:
                {
                    // Walk day by day so BYDAY selects days inside the interval's active weeks.
                    var candidate = wallStart.Date.AddDays(index);
                    wall = candidate.Add(wallStart.TimeOfDay);
                    var week = WeekIndex(wallStart.Date, candidate, rule.WeekStart);
                    matches = week % rule.Interval == 0 && rule.ByDay.Contains(candidate.DayOfWeek);
                    return true;
                }
            case RecurrenceFrequency.Monthly:
                {
                    var months = index * rule.Interval;
                    if (months > 12_000)
                    {
                        wall = wallStart;
                        return false;
                    }

                    var firstOfMonth = new DateTime(wallStart.Year, wallStart.Month, 1).AddMonths((int)months);
                    wall = firstOfMonth.Add(wallStart.TimeOfDay);
                    if (wallStart.Day > DateTime.DaysInMonth(firstOfMonth.Year, firstOfMonth.Month))
                    {
                        // RFC 5545 skips months without the anchor day.
                        matches = false;
                        return true;
                    }

                    wall = new DateTime(firstOfMonth.Year, firstOfMonth.Month, wallStart.Day).Add(wallStart.TimeOfDay);
                    return true;
                }
            default:
                wall = wallStart;
                return false;
        }
    }

    private static int WeekIndex(DateTime start, DateTime candidate, DayOfWeek weekStart)
    {
        var startWeek = StartOfWeek(start, weekStart);
        var candidateWeek = StartOfWeek(candidate, weekStart);
        return (candidateWeek - startWeek).Days / 7;
    }

    private static DateTime StartOfWeek(DateTime date, DayOfWeek first)
    {
        var delta = (7 + (int)date.DayOfWeek - (int)first) % 7;
        return date.Date.AddDays(-delta);
    }

    private static RRule? ParseRule(string raw, out bool supported)
    {
        supported = true;
        var parts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in raw.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=');
            if (separator <= 0 || separator == part.Length - 1)
            {
                supported = false;
                return null;
            }

            parts[part[..separator].Trim()] = part[(separator + 1)..].Trim();
        }

        var frequency = parts.GetValueOrDefault("FREQ", string.Empty).ToUpperInvariant() switch
        {
            "DAILY" => RecurrenceFrequency.Daily,
            "WEEKLY" => RecurrenceFrequency.Weekly,
            "MONTHLY" => RecurrenceFrequency.Monthly,
            _ => (RecurrenceFrequency?)null
        };
        if (frequency is null)
        {
            supported = false;
            return null;
        }

        if (parts.Keys.Any(key =>
                key.StartsWith("BY", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(key, "BYDAY", StringComparison.OrdinalIgnoreCase)) ||
            (parts.ContainsKey("COUNT") && parts.ContainsKey("UNTIL")))
        {
            supported = false;
            return null;
        }

        var interval = 1;
        if (parts.TryGetValue("INTERVAL", out var intervalText) &&
            (!int.TryParse(intervalText, NumberStyles.Integer, CultureInfo.InvariantCulture, out interval) || interval < 1))
        {
            supported = false;
            return null;
        }

        long? count = null;
        if (parts.TryGetValue("COUNT", out var countText))
        {
            if (!int.TryParse(countText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCount) ||
                parsedCount < 1)
            {
                supported = false;
                return null;
            }

            count = Math.Min(parsedCount, MaxOccurrencesPerEvent);
        }

        DateTimeOffset? until = null;
        if (parts.TryGetValue("UNTIL", out var untilText))
        {
            if (!TryParseDateTimeValue(untilText, null, TimeZoneInfo.Utc, out var parsedUntil, out _, out var untilIsDate))
            {
                supported = false;
                return null;
            }

            // A DATE UNTIL includes the whole day; compare against the next midnight.
            until = untilIsDate ? parsedUntil.AddDays(1) : parsedUntil;
        }

        var byDay = new HashSet<DayOfWeek>();
        if (parts.TryGetValue("BYDAY", out var byDayText))
        {
            if (frequency != RecurrenceFrequency.Weekly)
            {
                supported = false;
                return null;
            }

            foreach (var token in byDayText.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var code = token.Trim().ToUpperInvariant();
                if (code.Length != 2 || !TryParseDayOfWeek(code, out var day))
                {
                    supported = false;
                    return null;
                }

                byDay.Add(day);
            }
        }

        var weekStart = DayOfWeek.Monday;
        if (parts.TryGetValue("WKST", out var weekStartText))
        {
            var code = weekStartText.Trim().ToUpperInvariant();
            if (code.Length != 2 || !TryParseDayOfWeek(code, out weekStart))
            {
                supported = false;
                return null;
            }
        }

        return new RRule(frequency.Value, interval, count, until, byDay, weekStart);
    }

    private static bool TryParseDayOfWeek(string code, out DayOfWeek day)
    {
        day = code switch
        {
            "MO" => DayOfWeek.Monday,
            "TU" => DayOfWeek.Tuesday,
            "WE" => DayOfWeek.Wednesday,
            "TH" => DayOfWeek.Thursday,
            "FR" => DayOfWeek.Friday,
            "SA" => DayOfWeek.Saturday,
            "SU" => DayOfWeek.Sunday,
            _ => (DayOfWeek)(-1)
        };
        return (int)day >= 0;
    }

    private static IEnumerable<IReadOnlyList<string>> ReadComponents(string content)
    {
        var lines = Unfold(content);
        List<string>? current = null;
        foreach (var line in lines)
        {
            if (line.Equals("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                current = [];
                continue;
            }

            if (line.Equals("END:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                if (current is not null)
                {
                    yield return current;
                }

                current = null;
                continue;
            }

            if (current is not null && line.Length > 0)
            {
                current.Add(line);
            }
        }
    }

    private static List<string> Unfold(string content)
    {
        var normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lines = new List<string>();
        foreach (var raw in normalized.Split('\n'))
        {
            if (raw.Length > 0 && (raw[0] == ' ' || raw[0] == '\t'))
            {
                if (lines.Count > 0)
                {
                    lines[^1] += raw[1..];
                }

                continue;
            }

            lines.Add(raw);
        }

        return lines;
    }

    private static bool TryBuildEvent(
        IReadOnlyList<string> lines,
        CalendarSourceKind source,
        TimeZoneInfo localTimeZone,
        DateTimeOffset syncedAtUtc,
        out VEventProps? parsed)
    {
        parsed = null;
        var properties = new Dictionary<string, List<PropertyValue>>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines)
        {
            if (!TryParseProperty(line, out var property))
            {
                continue;
            }

            if (!properties.TryGetValue(property.Name, out var values))
            {
                values = [];
                properties[property.Name] = values;
            }

            values.Add(property);
        }

        if (!properties.TryGetValue("UID", out var uidValues) || uidValues.Count == 0)
        {
            return false;
        }

        var uid = UnescapeText(uidValues[0].Value).Trim();
        if (uid.Length == 0 ||
            !properties.TryGetValue("DTSTART", out var startValues) ||
            startValues.Count == 0 ||
            !TryParseDateProperty(startValues[0], localTimeZone, out var start, out _, out var allDay))
        {
            return false;
        }

        var zone = ResolveZone(startValues[0].Parameters.GetValueOrDefault("TZID"), localTimeZone);
        var startWall = TimeZoneInfo.ConvertTime(start, zone).DateTime;
        DateTimeOffset end;
        if (properties.TryGetValue("DTEND", out var endValues) &&
            endValues.Count > 0 &&
            TryParseDateProperty(endValues[0], localTimeZone, out var parsedEnd, out _, out _))
        {
            end = parsedEnd;
        }
        else if (properties.TryGetValue("DURATION", out var durationValues) &&
                 durationValues.Count > 0 &&
                 TryParseDuration(durationValues[0].Value, out var duration))
        {
            end = ResolveWallTime(startWall + duration, zone);
        }
        else if (allDay)
        {
            end = ResolveWallTime(startWall.AddDays(1), zone);
        }
        else
        {
            end = start;
        }

        if (end < start)
        {
            end = start;
        }

        var summary = properties.TryGetValue("SUMMARY", out var summaryValues) && summaryValues.Count > 0
            ? UnescapeText(summaryValues[0].Value).Trim()
            : string.Empty;
        var location = properties.TryGetValue("LOCATION", out var locationValues) && locationValues.Count > 0
            ? UnescapeText(locationValues[0].Value).Trim()
            : null;

        var exDates = new List<DateTimeOffset>();
        if (properties.TryGetValue("EXDATE", out var exDateValues))
        {
            foreach (var exDate in exDateValues)
            {
                foreach (var value in exDate.Value.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (TryParseDateTimeValue(
                            value,
                            exDate.Parameters.GetValueOrDefault("TZID"),
                            localTimeZone,
                            out var instant,
                            out _,
                            out _))
                    {
                        exDates.Add(instant);
                    }
                }
            }
        }

        DateTimeOffset? recurrenceInstant = null;
        if (properties.TryGetValue("RECURRENCE-ID", out var recurrenceValues) && recurrenceValues.Count > 0)
        {
            if (!TryParseDateProperty(recurrenceValues[0], localTimeZone, out var recurrenceId, out _, out _))
            {
                return false;
            }

            recurrenceInstant = recurrenceId;
        }

        parsed = new VEventProps(
            uid,
            source,
            summary,
            string.IsNullOrWhiteSpace(location) ? null : location,
            startValues[0].Parameters.GetValueOrDefault("TZID"),
            start,
            end,
            allDay,
            properties.TryGetValue("RRULE", out var ruleValues) && ruleValues.Count > 0 ? ruleValues[0].Value : null,
            exDates,
            recurrenceInstant,
            properties.ContainsKey("RDATE") || properties.ContainsKey("EXRULE"),
            syncedAtUtc);
        return true;
    }

    private static CalendarEvent ToEvent(VEventProps master, TimeZoneInfo localTimeZone)
    {
        var localDate = master.AllDay
            ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(master.StartUtc, ResolveZone(master.TimeZoneId, localTimeZone)).DateTime)
            : DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(master.StartUtc, localTimeZone).DateTime);
        return new CalendarEvent(
            master.Uid,
            master.Source,
            master.StartUtc,
            master.EndUtc,
            localDate,
            master.TimeZoneId,
            master.Summary,
            master.Location,
            master.AllDay,
            master.RecurrenceIdInstant?.ToString("O", CultureInfo.InvariantCulture),
            master.LastSyncedAtUtc);
    }

    private static bool TryParseDateProperty(
        PropertyValue property,
        TimeZoneInfo localTimeZone,
        out DateTimeOffset instant,
        out DateTime wall,
        out bool allDay)
    {
        var expectsAllDay = string.Equals(
            property.Parameters.GetValueOrDefault("VALUE"),
            "DATE",
            StringComparison.OrdinalIgnoreCase);
        if (!TryParseDateTimeValue(
                property.Value,
                property.Parameters.GetValueOrDefault("TZID"),
                localTimeZone,
                out instant,
                out wall,
                out var parsedAllDay))
        {
            allDay = false;
            return false;
        }

        allDay = expectsAllDay || parsedAllDay;
        return true;
    }

    private static bool TryParseDateTimeValue(
        string raw,
        string? timeZoneId,
        TimeZoneInfo localTimeZone,
        out DateTimeOffset instant,
        out DateTime wall,
        out bool allDay)
    {
        instant = default;
        wall = default;
        allDay = false;
        var value = raw.Trim().Trim('"');
        if (value.Length == 8 && value.All(char.IsAsciiDigit) &&
            DateTime.TryParseExact(value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out wall))
        {
            allDay = true;
            instant = ResolveWallTime(wall, ResolveZone(timeZoneId, localTimeZone));
            return true;
        }

        var isUtc = value.EndsWith('Z');
        var withoutZone = isUtc ? value[..^1] : value;
        string[] formats = ["yyyyMMdd'T'HHmmss", "yyyyMMdd'T'HHmm"];
        if (!DateTime.TryParseExact(
                withoutZone,
                formats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out wall))
        {
            return false;
        }

        if (isUtc)
        {
            instant = new DateTimeOffset(DateTime.SpecifyKind(wall, DateTimeKind.Utc));
            return true;
        }

        instant = ResolveWallTime(wall, ResolveZone(timeZoneId, localTimeZone));
        return true;
    }

    private static DateTimeOffset ResolveWallTime(DateTime wall, TimeZoneInfo zone)
    {
        var value = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        for (var i = 0; i < 3 && zone.IsInvalidTime(value); i++)
        {
            value = value.AddHours(1);
        }

        if (zone.IsAmbiguousTime(value))
        {
            var offset = zone.GetAmbiguousTimeOffsets(value).Max();
            return new DateTimeOffset(value, offset).ToUniversalTime();
        }

        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(value, zone), TimeSpan.Zero);
    }

    private static TimeZoneInfo ResolveZone(string? timeZoneId, TimeZoneInfo fallback)
    {
        if (string.IsNullOrWhiteSpace(timeZoneId))
        {
            return fallback;
        }

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId.Trim().Trim('"'));
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return fallback;
        }
    }

    private static DateTimeOffset StartOfLocalDay(DateOnly date, TimeZoneInfo zone) =>
        ResolveWallTime(date.ToDateTime(TimeOnly.MinValue), zone);

    private static bool TryParseDuration(string raw, out TimeSpan duration)
    {
        duration = TimeSpan.Zero;
        var value = raw.Trim();
        if (value.Length < 2 || value[0] != 'P')
        {
            return false;
        }

        var body = value[1..];
        var timeIndex = body.IndexOf('T');
        var datePart = timeIndex >= 0 ? body[..timeIndex] : body;
        var timePart = timeIndex >= 0 ? body[(timeIndex + 1)..] : string.Empty;

        var total = TimeSpan.Zero;
        if (!TryParseDurationPart(datePart, "W", TimeSpan.FromDays(7), ref total) ||
            !TryParseDurationPart(datePart, "D", TimeSpan.FromDays(1), ref total) ||
            !TryParseDurationPart(timePart, "H", TimeSpan.FromHours(1), ref total) ||
            !TryParseDurationPart(timePart, "M", TimeSpan.FromMinutes(1), ref total) ||
            !TryParseDurationPart(timePart, "S", TimeSpan.FromSeconds(1), ref total))
        {
            return false;
        }

        duration = total;
        return true;
    }

    private static bool TryParseDurationPart(string text, string suffix, TimeSpan unit, ref TimeSpan total)
    {
        var index = text.IndexOf(suffix, StringComparison.Ordinal);
        if (index < 0)
        {
            return true;
        }

        var start = index;
        while (start > 0 && char.IsAsciiDigit(text[start - 1]))
        {
            start--;
        }

        if (start == index ||
            !int.TryParse(text[start..index], NumberStyles.Integer, CultureInfo.InvariantCulture, out var amount) ||
            amount < 0)
        {
            return false;
        }

        total += unit * amount;
        return true;
    }

    private static bool TryParseProperty(string line, out PropertyValue property)
    {
        property = default!;
        var colon = line.IndexOf(':');
        if (colon <= 0)
        {
            return false;
        }

        var namePart = line[..colon];
        var value = line[(colon + 1)..];
        var segments = namePart.Split(';');
        var name = segments[0].Trim().ToUpperInvariant();
        if (name.Length == 0)
        {
            return false;
        }

        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var segment in segments.Skip(1))
        {
            var equals = segment.IndexOf('=');
            if (equals <= 0)
            {
                continue;
            }

            parameters[segment[..equals].Trim()] = segment[(equals + 1)..].Trim();
        }

        property = new PropertyValue(name, parameters, value);
        return true;
    }

    private static string UnescapeText(string value)
    {
        if (!value.Contains('\\', StringComparison.Ordinal))
        {
            return value;
        }

        var builder = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var character = value[i];
            if (character != '\\' || i + 1 >= value.Length)
            {
                builder.Append(character);
                continue;
            }

            i++;
            builder.Append(value[i] switch
            {
                'n' or 'N' => '\n',
                ',' => ',',
                ';' => ';',
                '\\' => '\\',
                _ => value[i]
            });
        }

        return builder.ToString();
    }

    private sealed record PropertyValue(
        string Name,
        IReadOnlyDictionary<string, string> Parameters,
        string Value);

    private sealed record VEventProps(
        string Uid,
        CalendarSourceKind Source,
        string Summary,
        string? Location,
        string? TimeZoneId,
        DateTimeOffset StartUtc,
        DateTimeOffset EndUtc,
        bool AllDay,
        string? RRule,
        IReadOnlyList<DateTimeOffset> ExDates,
        DateTimeOffset? RecurrenceIdInstant,
        bool HasUnsupportedRecurrenceData,
        DateTimeOffset LastSyncedAtUtc);

    private enum RecurrenceFrequency
    {
        Daily,
        Weekly,
        Monthly
    }

    private sealed record RRule(
        RecurrenceFrequency Frequency,
        int Interval,
        long? Count,
        DateTimeOffset? UntilUtc,
        HashSet<DayOfWeek> ByDay,
        DayOfWeek WeekStart);
}
