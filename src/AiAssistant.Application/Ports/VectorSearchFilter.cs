namespace AiAssistant.Application.Ports;

/// <summary>
/// Optional metadata filter applied inside the vector index before Top-K selection.
/// Passing the date range down avoids the "global Top-K then filter" recall bug for historical ranges.
/// </summary>
public sealed record VectorSearchFilter(
    DateOnly? FromLocalDate = null,
    DateOnly? ToLocalDate = null,
    IReadOnlySet<string>? AppNames = null)
{
    public static VectorSearchFilter Empty { get; } = new();
}
