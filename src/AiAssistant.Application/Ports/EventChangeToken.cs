namespace AiAssistant.Application.Ports;

/// <summary>
/// Cheap change detector for one local-date range. Any insert, replace or delete changes at least one
/// component, so an unchanged token means the report evidence cannot have changed. It is only a
/// pre-filter: the evidence fingerprint remains the authority for what the report was built from.
/// </summary>
public sealed record EventChangeToken(long EventCount, long MaxRowId, string? LastOccurredAtUtc);
