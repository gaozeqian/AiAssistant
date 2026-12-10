namespace AiAssistant.Application.Ports;

/// <summary>
/// One (local date, application) bucket for the read-only MCP activity statistics. Aggregating in
/// the repository keeps <c>activity_stats</c> correct for ranges larger than a single query page;
/// the previous MCP implementation loaded at most 10,000 events and silently truncated the rest.
/// </summary>
public sealed record ActivityDayAppCount(DateOnly LocalDate, string AppName, int EventCount);
